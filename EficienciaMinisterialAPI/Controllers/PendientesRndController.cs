using System.Data;
using System.Diagnostics;
using ClosedXML.Excel;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles = "PRIMER_RESPONDIENTE,SUPER_USUARIO")]
[Route("api/primer-respondiente/pendientes-rnd")]
public sealed class PendientesRndController(SqlConnectionFactory factory, CruceRndService rnd, IMemoryCache cache, ILogger<PendientesRndController> logger) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;
    private bool PuedeUsarEntidad(byte entidad) => Usuario.Rol == "SUPER_USUARIO" || Usuario.Ambito == "NACIONAL"
        || (Usuario.Ambito == "ESTATAL" && Usuario.Entidad == entidad);
    private const string Pendientes = """
        FROM primer_respondiente.registro r JOIN primer_respondiente.carga c ON c.id=r.id_carga
        JOIN catalogo.entidad e ON e.id=r.entidad
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0 AND c.periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable) AND r.estado_cruce IN ('NO_LOCALIZADO','POR_REVISAR')
        AND (@Rol='SUPER_USUARIO' OR (c.institucion=@Institucion
            AND (@Ambito='NACIONAL' OR (@Ambito='ESTATAL' AND r.entidad=@Entidad))))
        """;
    private const string Consulta = """
        SELECT r.id, r.fila FilaExcel, r.folio_rnd Folio, r.nombre_detenido Nombre, r.fecha_detencion Fecha,
               r.corporacion, r.entidad, c.periodo_inicio Inicio, c.periodo_fin Fin, c.folio FolioEntrega,
               COALESCE(CONVERT(varchar(33),r.rnd_consultado_utc,126),'') Version, e.nombre EntidadReportada, COALESCE(r.folio_rnd_original,r.folio_rnd) FolioOriginal
        """;
    private object Parametros(Guid id) => new { id, Usuario.Rol, Usuario.Institucion, Usuario.Ambito, Usuario.Entidad };
    public sealed record Fila(long Id, int FilaExcel, string Folio, string Nombre, DateTime Fecha,
        string Corporacion, byte Entidad, DateTime Inicio, DateTime Fin, string FolioEntrega, string Version, string EntidadReportada, string FolioOriginal);

    private sealed record VistaPrevia(Guid Entrega, int UsuarioId, int AccesoId, List<Fila> Originales,
        List<Fila> Correcciones, ResultadoCruceRnd Cruce);

    private const string Filas = Consulta + " " + Pendientes + " AND c.id=@id ORDER BY r.fila";
    private static readonly string[] Encabezados = ["Referencia", "Folio RND", "Nombre informado", "Fecha de detención", "Versión"];
    private const string EncabezadoEntidad = "Entidad reportada";

    [HttpGet]
    public async Task<IActionResult> Listar()
    {
        await using var db = await factory.AbrirAsync();
        return Ok(await db.QueryAsync("SELECT c.id, c.folio, c.institucion, c.periodo_inicio inicio, c.periodo_fin fin, COUNT(*) pendientes " +
            Pendientes + " GROUP BY c.id,c.folio,c.institucion,c.periodo_inicio,c.periodo_fin ORDER BY inicio DESC, c.folio", Usuario));
    }

    [HttpGet("{id:guid}/excel")]
    public async Task<IActionResult> Descargar(Guid id)
    {
        await using var db = await factory.AbrirAsync();
        var filas = (await db.QueryAsync<Fila>(Filas, Parametros(id))).ToList();
        if(filas.Count == 0) return NotFound();
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("Pendientes RND");
        hoja.Cell(1, 1).InsertData(new[] { Encabezados });
        hoja.Cell(1, 6).Value = EncabezadoEntidad;
        for(var i = 0; i < filas.Count; i++)
        {
            var fila = filas[i];
            hoja.Cell(i + 2, 1).Value = fila.Id.ToString();
            hoja.Cell(i + 2, 2).Value = fila.Folio;
            hoja.Cell(i + 2, 3).Value = fila.Nombre;
            hoja.Cell(i + 2, 4).Value = fila.Fecha;
            hoja.Cell(i + 2, 5).Value = fila.Version;
            hoja.Cell(i + 2, 6).Value = fila.EntidadReportada;
        }
        hoja.Column(4).Style.DateFormat.Format = "dd/mm/yyyy";
        hoja.Column(5).Hide();
        EstiloExcel.Encabezado(hoja, 6);
        hoja.Columns(1, 4).Width = 26;
        hoja.Column(3).Width = 46;
        hoja.Column(6).Width = 36;
        var catalogo = await CatalogoRepository.EntidadesCapturaAsync(db, incluirAlias: false);
        var opciones = catalogo.Where(e => PuedeUsarEntidad(e.Value)).Select(e => e.Key).ToList();
        if(opciones.Count > 0)
        {
            var lista = libro.AddWorksheet("Entidades");
            lista.Cell(1, 1).InsertData(opciones);
            var validacion = hoja.Range(2, 6, filas.Count + 1, 6).CreateDataValidation();
            validacion.List(lista.Range(1, 1, opciones.Count, 1), true);
            validacion.ShowErrorMessage = false; // La API también admite los alias del catálogo.
            lista.Hide();
        }
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return File(salida.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Pendientes_RND_{filas[0].FolioEntrega}.xlsx");
    }

    [HttpPost("{id:guid}/vista-previa")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public Task<IActionResult> Previsualizar(Guid id, IFormFile archivo) => ProcesarAsync(id, archivo, true, null);

    [HttpPost("{id:guid}/cruzar")]
    [RequestSizeLimit(12 * 1024 * 1024)]
    public Task<IActionResult> Cruzar(Guid id, IFormFile archivo, [FromForm] Guid? token = null) =>
        ProcesarAsync(id, archivo, false, token);

    private async Task<IActionResult> ProcesarAsync(Guid id, IFormFile archivo, bool previsualizar, Guid? token)
    {
        if(archivo.Length == 0 || !string.Equals(Path.GetExtension(archivo.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { mensaje = "Seleccione un archivo Excel .xlsx." });
        await using var db = await factory.AbrirAsync();
        var parametros = Parametros(id);
        var consulta = Filas;
        var originales = (await db.QueryAsync<Fila>(consulta, parametros)).ToList();
        if(originales.Count == 0) return NotFound();
        List<Fila> correcciones = [];
        try
        {
            using var entrada = archivo.OpenReadStream();
            using var libro = new XLWorkbook(entrada);
            var hoja = libro.Worksheet("Pendientes RND");
            // Solo las plantillas anteriores de cinco columnas conservan la entidad sin capturarla.
            var conEntidad = hoja.LastColumnUsed()?.ColumnNumber() >= 6;
            if(!Encabezados.Select((encabezado, i) => hoja.Cell(1, i + 1).GetString() == encabezado).All(v => v)
                || (conEntidad && hoja.Cell(1, 6).GetString() != EncabezadoEntidad))
                return BadRequest(new { mensaje = "Conserve los encabezados del Excel descargado." });
            var prefijos = await CatalogoRepository.PrefijosAsync(db);
            var catalogo = ExcelCargaService.NormalizarCatalogo(await CatalogoRepository.EntidadesCapturaAsync(db, incluirAlias: true));
            var pendientes = originales.ToDictionary(f => f.Id);
            foreach(var fila in hoja.RowsUsed().Where(f => f.RowNumber() > 1))
            {
                if(fila.Cells(1, 6).Any(c => c.HasFormula))
                    return BadRequest(new { mensaje = $"Use valores sin fórmulas en la fila {fila.RowNumber()} del Excel." });
                if(!long.TryParse(fila.Cell(1).GetString(), out var referencia) ||
                    !pendientes.Remove(referencia, out var original) || fila.Cell(5).GetString() != original.Version)
                    return BadRequest(new { mensaje = "El Excel contiene referencias repetidas, ajenas o desactualizadas. Descargue la lista vigente." });
                var folio = fila.Cell(2).GetString().Trim();
                if(ReglasCruceRnd.EsFaltaAdministrativa(folio))
                    return BadRequest(new { mensaje = $"La fila {fila.RowNumber()} contiene un folio de falta administrativa." });
                var nombre = fila.Cell(3).GetString().Trim();
                if(folio.Length > 40 || nombre.Length > 300 || (folio.Length == 0 && nombre.Length == 0))
                    return BadRequest(new { mensaje = $"Revise el folio y el nombre en la fila {fila.RowNumber()} del Excel." });
                if(!ExcelCargaService.LeerFecha(fila.Cell(4), out var fecha))
                    return BadRequest(new { mensaje = $"Capture la fecha de detención como fecha de Excel en la fila {fila.RowNumber()}." });
                var reportada = conEntidad ? fila.Cell(6).GetString().Trim() : original.EntidadReportada;
                var entidad = original.Entidad;
                if(conEntidad && reportada.Length == 0 && ExcelCargaService.EntidadDeFolio(folio,fecha,prefijos,out var codigo))
                {
                    entidad = codigo.Id;
                    reportada = codigo.Nombre;
                }
                else if(conEntidad && !catalogo.TryGetValue(ExcelCargaService.Normalizar(reportada), out entidad))
                    return BadRequest(new { mensaje = $"La entidad de la fila {fila.RowNumber()} no está en el catálogo de captura." });
                if(!PuedeUsarEntidad(entidad))
                    return BadRequest(new { mensaje = $"La entidad de la fila {fila.RowNumber()} queda fuera del alcance de su acceso." });
                correcciones.Add(original with { Folio = folio, Nombre = nombre, Fecha = fecha.Date,
                    Entidad = entidad, EntidadReportada = reportada });
            }
            if(pendientes.Count != 0)
                return BadRequest(new { mensaje = "El Excel debe contener exactamente todos los pendientes de esta entrega." });
        }
        catch(Exception ex) when(ex is InvalidDataException or ArgumentException or FormatException or System.Xml.XmlException or ClosedXML.Excel.Exceptions.ClosedXMLException)
        {
            return BadRequest(new { mensaje = "No fue posible leer el Excel de pendientes." });
        }

        var solicitudes = correcciones.Select((f, i) => new RegistroCarga(i + 1, f.Corporacion,
            f.Folio, f.Fecha, "", f.Nombre, f.Entidad, "", f.FolioOriginal)).ToList();
        ResultadoCruceRnd resultado;
        if(token is Guid previo)
        {
            if(!cache.TryGetValue(previo, out VistaPrevia? vista) || vista is null ||
               vista.Entrega != id || vista.UsuarioId != Usuario.Id || vista.AccesoId != Usuario.IdAcceso ||
               !vista.Originales.SequenceEqual(originales) || !vista.Correcciones.SequenceEqual(correcciones))
                return Conflict(new { mensaje = "La vista previa caducó o la entrega cambió. Vuelve a validar el Excel." });
            resultado = vista.Cruce;
        }
        else
        {
            resultado = await rnd.CruzarAsync(solicitudes, originales[0].Inicio, originales[0].Fin, id);
        }
        if(resultado.Administrativas.Values.Any(filas => filas.Count > 0))
            return Conflict(new { mensaje = "El cruce encontró faltas administrativas. Revise la entrega mediante Reaperturas." });

        var observaciones = new List<object>();
        var enlaces = resultado.Enlaces(fila => correcciones[fila - 1].Id);
        var metodos = resultado.Metodos;
        for(var i = 0; i < correcciones.Count; i++)
        {
            int fila = i + 1;
            long referencia = correcciones[i].Id;
            if(resultado.Revisiones.TryGetValue(fila, out var motivo))
                observaciones.Add(new { referencia, tipo = "Por revisar", mensaje = motivo });
            if(resultado.FoliosFueraDePeriodo.Contains(fila))
                observaciones.Add(new { referencia, tipo = "Advertencia", mensaje = "La fecha del folio está fuera del periodo. El folio también se buscó en RND." });
            if(resultado.NombresConOtraFecha.Contains(fila))
            {
                var mensaje = resultado.Filas.ContainsKey(fila)
                    ? "Localizado por nombre. La fecha de RND difiere de la informada o no está disponible."
                    : "Coincidencia en faltas administrativas con otra fecha. El registro sigue pendiente.";
                observaciones.Add(new { referencia, tipo = "Advertencia", mensaje });
            }
        }
        if(previsualizar)
        {
            var entidadesPendientes = correcciones.Select(c => (int)c.Entidad).Distinct().ToArray();
            var entregas = await HistorialController.ObtenerAcuseAsync(factory, Usuario, id.ToString(), false, entidadesPendientes);
            var entrega = entregas.SingleOrDefault(e => e.Id.Equals(id.ToString(), StringComparison.OrdinalIgnoreCase) && e.Modulo == "Primer respondiente");
            if(entrega is null) return NotFound(new { mensaje = "No fue posible generar la vista previa del acuse para esta entrega." });
            var localizadosPrevios = resultado.Filas.Count;
            entrega.Localizados += localizadosPrevios;
            var pdf = AcuseCargaService.CrearPorPeriodo(entregas, previo: true, actualizacion: true);
            var nuevoToken = Guid.NewGuid();
            cache.Set(nuevoToken, new VistaPrevia(id, Usuario.Id, Usuario.IdAcceso, originales, correcciones, resultado), TimeSpan.FromMinutes(15));
            return Ok(new
            {
                token = nuevoToken, pdf = Convert.ToBase64String(pdf), tabla = resultado.FechaFuente.ToString("dd/MM/yyyy"), localizados = localizadosPrevios,
                pendientes = originales.Count - localizadosPrevios, observaciones, enlaces, metodos,
                referenciasConOtraFecha = correcciones.Where((_, i) => resultado.NombresConOtraFecha.Contains(i + 1)).Select(f => f.Id),
                referenciasLocalizadasConOtraFecha = correcciones.Where((_, i) =>
                    resultado.NombresConOtraFecha.Contains(i + 1) && resultado.Filas.ContainsKey(i + 1)).Select(f => f.Id)
            });
        }

        var reloj = Stopwatch.StartNew();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.Serializable);
        var periodo = originales[0];
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @r int;
            EXEC @r=sys.sp_getapplock @Resource=@recurso,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
            SELECT @r;
            """, new { recurso = $"EM-FISCALIA-{periodo.Inicio:yyyyMMdd}-{periodo.Fin:yyyyMMdd}" }, tx);
        if(bloqueo < 0) return Conflict(new { mensaje = "Hay una entrega en curso. Intente nuevamente." });
        var vigentes = await db.QueryAsync<Fila>(consulta, parametros, tx);
        if(!vigentes.SequenceEqual(originales))
            return Conflict(new { mensaje = "Los pendientes cambiaron. Descargue la lista vigente." });

        using var cambios = new DataTable();
        cambios.Columns.Add("id", typeof(long));
        cambios.Columns.Add("folio", typeof(string));
        cambios.Columns.Add("nombre", typeof(string));
        cambios.Columns.Add("corporacion", typeof(string));
        cambios.Columns.Add("fecha", typeof(DateTime));
        cambios.Columns.Add("entidad", typeof(byte));
        cambios.Columns.Add("estado", typeof(string));
        var entidades = new HashSet<byte>();
        var localizados = 0;
        var referenciasConOtraFecha = new List<long>();
        var referenciasLocalizadasConOtraFecha = new List<long>();
        var crucesGuardados = new List<(long Registro, List<CoincidenciaRnd> Cruces)>();
        for(var i = 0; i < correcciones.Count; i++)
        {
            var fila = correcciones[i];
            var cruces = resultado.Filas.GetValueOrDefault(i + 1) ?? [];
            if(resultado.NombresConOtraFecha.Contains(i + 1))
            {
                referenciasConOtraFecha.Add(fila.Id);
                if(cruces.Count > 0)
                    referenciasLocalizadasConOtraFecha.Add(fila.Id);
            }
            var estado = resultado.Estado(i + 1);
            cambios.Rows.Add(fila.Id, fila.Folio, fila.Nombre, fila.Corporacion, fila.Fecha, fila.Entidad, estado);
            crucesGuardados.Add((fila.Id, cruces));
            if(cruces.Count > 0)
            {
                localizados++;
                entidades.Add(fila.Entidad);
            }
        }
        await db.ExecuteAsync("""
            CREATE TABLE #CambiosRnd (
                id bigint PRIMARY KEY,
                folio varchar(40) COLLATE DATABASE_DEFAULT NOT NULL,
                nombre nvarchar(300) COLLATE DATABASE_DEFAULT NOT NULL,
                corporacion varchar(20) COLLATE DATABASE_DEFAULT NOT NULL,
                fecha date NOT NULL,
                entidad tinyint NOT NULL,
                estado varchar(20) NOT NULL
            );
            """, transaction: tx);
        await DatosRelacionales.CopiarAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, cambios, "#CambiosRnd");
        var referenciaDuplicada = await db.ExecuteScalarAsync<long?>("""
            SELECT TOP (1) x.id
            FROM #CambiosRnd x
            JOIN primer_respondiente.registro r ON r.corporacion=x.corporacion
                AND r.fecha_detencion=x.fecha AND r.id<>x.id
            JOIN primer_respondiente.carga c ON r.id_carga=c.id
            WHERE c.vigente=1 AND c.estado='CONFIRMADA'
                AND (c.periodo_inicio<>@Inicio OR c.periodo_fin<>@Fin)
                AND ((x.nombre<>'' AND r.nombre_detenido=x.nombre) OR
                     (x.folio<>'' AND r.folio_rnd=x.folio AND (x.nombre='' OR r.nombre_detenido='' OR r.nombre_detenido=x.nombre)))
            ORDER BY x.id;
            """, new { periodo.Inicio, periodo.Fin }, tx);
        if(referenciaDuplicada is long referenciaEnConflicto)
            return Conflict(new { mensaje = $"La referencia {referenciaEnConflicto} coincide con un registro de otra quincena." });
        await db.ExecuteAsync($"""
            SELECT r.id, r.folio_rnd,r.nombre_detenido,r.fecha_detencion,r.entidad,r.estado_cruce,
                (SELECT m.folio,m.id_detenido,m.id_detencion FROM primer_respondiente.coincidencia_rnd m WHERE m.registro=r.id ORDER BY m.orden FOR JSON PATH) AS coincidencias
            INTO #OrigenFiscalia
            FROM primer_respondiente.registro r JOIN #CambiosRnd x ON x.id=r.id
            WHERE EXISTS (SELECT 1 FROM fiscalia.respuesta s WHERE s.registro=r.id AND s.vigente=1);
            """, transaction: tx);
        await db.ExecuteAsync("""
            UPDATE r SET folio_rnd_original=COALESCE(r.folio_rnd_original,r.folio_rnd),
                nombre_detenido_original=COALESCE(r.nombre_detenido_original,r.nombre_detenido),
                fecha_detencion_original=COALESCE(r.fecha_detencion_original,r.fecha_detencion),
                entidad_original=COALESCE(r.entidad_original,r.entidad),
                folio_rnd=x.folio,nombre_detenido=x.nombre,fecha_detencion=x.fecha,entidad=x.entidad,estado_cruce=x.estado,
                rnd_tabla=@Tabla,rnd_fecha_fuente=@FechaFuente,rnd_consultado_utc=SYSUTCDATETIME()
            FROM primer_respondiente.registro r JOIN #CambiosRnd x ON r.id=x.id;
            DELETE c FROM primer_respondiente.coincidencia_rnd c JOIN #CambiosRnd x ON c.registro=x.id;
            """, new { resultado.Tabla, resultado.FechaFuente }, tx);
        await DatosRelacionales.GuardarCrucesAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, crucesGuardados);
        if(await DatosRelacionales.ConflictoDeFoliosAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, id, pendientes: true))
            return Conflict(new { mensaje = "Un folio se asignó a otra detención. Vuelva a validar los pendientes." });
        await db.ExecuteAsync("DROP TABLE #CambiosRnd;", transaction: tx);
        await db.ExecuteAsync(DatosRelacionales.ActualizarDuplicadosRnd, transaction: tx);
        await DatosRelacionales.InvalidarRespuestasFiscaliaAsync(db, tx, $"""
            SELECT r.id FROM primer_respondiente.registro r JOIN #OrigenFiscalia a ON a.id=r.id
            WHERE EXISTS (
                SELECT r.folio_rnd,r.nombre_detenido,r.fecha_detencion,r.entidad,CASE WHEN r.estado_cruce='POR_REVISAR' THEN 'NO_LOCALIZADO' ELSE r.estado_cruce END,
                    (SELECT m.folio,m.id_detenido,m.id_detencion FROM primer_respondiente.coincidencia_rnd m WHERE m.registro=r.id ORDER BY m.orden FOR JSON PATH)
                EXCEPT SELECT a.folio_rnd,a.nombre_detenido,a.fecha_detencion,a.entidad,CASE WHEN a.estado_cruce='POR_REVISAR' THEN 'NO_LOCALIZADO' ELSE a.estado_cruce END,a.coincidencias
            )
            """, new { }, "CAMBIO_RND");
        await db.ExecuteAsync("DROP TABLE #OrigenFiscalia;", transaction: tx);
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion,id_carga) VALUES(@Id,'RECRUZAR_PENDIENTES_RND',@idCarga)",
            new { Usuario.Id, idCarga = id }, tx);
        await tx.CommitAsync();
        logger.LogInformation("Confirmación de pendientes RND {Carga}: {Filas} filas, {Localizados} localizados, entidades {Entidades} en {Ms} ms",
            id, originales.Count, localizados, string.Join(",", entidades), reloj.ElapsedMilliseconds);
        if(token is Guid confirmado) cache.Remove(confirmado);
        return Ok(new { localizados, pendientes = originales.Count - localizados, observaciones, enlaces, metodos, referenciasConOtraFecha, referenciasLocalizadasConOtraFecha });
    }
}
