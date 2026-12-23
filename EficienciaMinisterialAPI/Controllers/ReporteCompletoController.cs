using ClosedXML.Excel;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles="FISCALIA,SUPER_USUARIO,CONSULTA_FISCALIA"), Route("api/informes/completo")]
public sealed class ReporteCompletoController(SqlConnectionFactory factory) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;
    private bool Nacional => Usuario.Rol == "SUPER_USUARIO" || Usuario.Ambito == "NACIONAL";
    private bool AmbasFiscalias => Usuario.Rol=="SUPER_USUARIO" || (Usuario.Rol=="CONSULTA" && Usuario.ModuloConsulta=="AMBOS" && Nacional);
    private object Alcance(DateTime? inicio=null, byte? entidad=null, string? corporacion=null, int? anio=null, int? mes=null, int? quincena=null, string? fiscalia=null) => new { nacional=Nacional, asignada=Usuario.Entidad,
        ambos=AmbasFiscalias, fiscalia,
        institucion=Usuario.Institucion, inicio=inicio?.Date, entidad, corporacion, anio, mes, quincena };
    private const string Uniones = """
        FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON c.id=r.id_carga
        JOIN catalogo.entidad e ON e.id=r.entidad JOIN catalogo.institucion i ON i.codigo=c.institucion
        """;
    private const string AlcanceSql = """
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0 AND (@nacional=1 OR r.entidad=@asignada)
        AND (@institucion IS NULL OR c.institucion=@institucion)
        """;
    private const string Fuente = Uniones + " " + AlcanceSql;
    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos()
    {
        await using var db=await factory.AbrirAsync();
        var periodos=await db.QueryAsync<PeriodoInfo>("SELECT DISTINCT c.periodo_inicio Inicio,c.periodo_fin Fin "+Fuente+" ORDER BY Inicio DESC",Alcance());
        var entidades=await db.QueryAsync("SELECT DISTINCT e.id,e.nombre "+Fuente+" ORDER BY e.nombre",Alcance());
        var corporaciones=await db.QueryAsync("SELECT DISTINCT i.codigo,i.nombre "+Fuente+" ORDER BY i.nombre",Alcance());
        return Ok(new {periodos,entidades,corporaciones,nacional=Nacional,ambasFiscalias=AmbasFiscalias});
    }

    [HttpGet("tablero-presidencial/filtros")]
    [Authorize(Roles = "SUPER_USUARIO,CONSULTA_FISCALIA")]
    public async Task<IActionResult> FiltrosTablero()
    {
        await using var db = await factory.AbrirAsync();
        var anios = await db.QueryAsync<int>("SELECT DISTINCT YEAR(c.periodo_inicio) anio " + Fuente + " ORDER BY anio DESC", Alcance());
        var entidades = await db.QueryAsync("SELECT DISTINCT e.id,e.nombre " + Fuente + " ORDER BY e.nombre", Alcance());
        return Ok(new { anios, entidades });
    }

    [HttpGet("tablero-presidencial")]
    [Authorize(Roles = "SUPER_USUARIO,CONSULTA_FISCALIA")]
    public async Task<IActionResult> DescargarTableroPresidencial(int? anio, int? mes, int? quincena, byte? entidad)
    {
        await using var db = await factory.AbrirAsync();
        var filas = await db.QueryAsync<FilaTablero>(
            "SELECT i.codigo AS Codigo, i.nombre AS Corporacion, m.id_detenido IdDetenido, " +
            "m.id_detencion IdDetencion, m.entidad Entidad, m.municipio Municipio, m.fecha_detencion FechaDetencion " +
            Uniones + " JOIN primer_respondiente.coincidencia_rnd m ON m.registro=r.id " + AlcanceSql + " " + """
             AND r.estado_cruce='LOCALIZADO'
             AND (@anio IS NULL OR YEAR(c.periodo_inicio)=@anio)
             AND (@mes IS NULL OR MONTH(c.periodo_inicio)=@mes)
             AND (@quincena IS NULL OR CASE WHEN DAY(c.periodo_inicio)<=15 THEN 1 ELSE 2 END=@quincena)
             AND (@entidad IS NULL OR r.entidad=@entidad)
             ORDER BY r.rnd_fecha_fuente DESC, r.id
            """, new { nacional=Nacional, asignada=Usuario.Entidad, institucion=Usuario.Institucion,
                anio, mes, quincena, entidad }, commandTimeout: 180);

        var detenidos = filas.Where(f => f.FechaDetencion.HasValue && !string.IsNullOrWhiteSpace(f.IdDetenido)
                && !string.IsNullOrWhiteSpace(f.IdDetencion))
            .DistinctBy(f => (f.Codigo, f.IdDetenido.Trim(), f.IdDetencion.Trim()));

        var resumen = detenidos.GroupBy(f => (Corporacion: f.Codigo switch
            {
                "SEMAR" => "Marina",
                "SEDENA" => "SEDENA",
                "SSPC" => "SSPC",
                _ => f.Corporacion
            },
            Entidad: f.Entidad?.Trim().ToUpperInvariant() ?? "",
            Municipio: f.Municipio?.Trim().ToUpperInvariant() ?? "",
            Fecha: f.FechaDetencion!.Value.Date))
            .OrderBy(g => g.Key.Corporacion).ThenBy(g => g.Key.Entidad)
            .ThenBy(g => g.Key.Municipio).ThenBy(g => g.Key.Fecha).ToList();

        if(resumen.Count >= XLHelper.MaxRowNumber)
            return BadRequest(new { mensaje = "El resumen supera el límite de filas de Excel." });

        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("Resumen");
        string[] titulos = ["corporacion", "entidad_detencion_rnd", "municipio_detencion_rnd",
            "fecha_detencion", "año", "mes", "dia", "rubro", "unidad", "cantidad"];
        hoja.Cell(1, 1).InsertData(new[] { titulos });
        if(resumen.Count > 0) hoja.Cell(2, 1).InsertData(resumen.Select(g => new object[] {
            g.Key.Corporacion, g.Key.Entidad, g.Key.Municipio, g.Key.Fecha,
            g.Key.Fecha.Year, g.Key.Fecha.Month, g.Key.Fecha.Day, "Detenciones", "Detenidos", g.Count()
        }));
        EstiloExcel.Encabezado(hoja, titulos.Length);
        hoja.Column(4).Style.DateFormat.Format = "dd/mm/yyyy";
        hoja.Columns(1, titulos.Length).AdjustToContents();
        hoja.Range(1, 1, resumen.Count + 1, titulos.Length).SetAutoFilter();

        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        Response.Headers.CacheControl = "no-store";
        return File(salida.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Tablero_Presidencial.xlsx");
    }

    private sealed class FilaTablero
    {
        public string Codigo { get; set; } = "";
        public string Corporacion { get; set; } = "";
        public string IdDetenido { get; set; } = "";
        public string IdDetencion { get; set; } = "";
        public string? Entidad { get; set; }
        public string? Municipio { get; set; }
        public DateTime? FechaDetencion { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> Consultar(DateTime? inicio=null, byte? entidad=null, bool excel=false, string? corporacion=null, string? texto=null, int? anio=null, int? mes=null, int? quincena=null, string? fiscalia=null)
    {
        if(fiscalia!=null && (!AmbasFiscalias || fiscalia is not ("F" or "E"))) return BadRequest();
        if((inicio is null && anio is null) || anio is < 1 or > 9999 || mes is < 1 or > 12 || quincena is < 1 or > 2 || (!Nacional && entidad.HasValue && entidad!=Usuario.Entidad)) return BadRequest();
        await using var db=await factory.AbrirAsync();
        var registros=await db.QueryAsync<SeguimientoExcel.Fila>($"""
            WITH base AS (SELECT r.id,c.folio Entrega,r.folio_rnd Folio,r.nombre_detenido Nombre,r.fecha_detencion Fecha,
                e.nombre Entidad,i.nombre Corporacion,r.estado_cruce Cruce,{DatosRelacionales.CoincidenciasRnd} Coincidencias,r.fila
            """+" "+Fuente+" AND (@inicio IS NULL OR c.periodo_inicio=@inicio) AND (@anio IS NULL OR YEAR(c.periodo_inicio)=@anio) AND (@mes IS NULL OR MONTH(c.periodo_inicio)=@mes) AND (@quincena IS NULL OR CASE WHEN DAY(c.periodo_inicio)<=15 THEN 1 ELSE 2 END=@quincena) AND (@entidad IS NULL OR r.entidad=@entidad) AND (@corporacion IS NULL OR c.institucion=@corporacion)) "+$"""
            SELECT b.*, d.tipo Fiscalia, s.incompetencia,
                CASE WHEN t.id IS NOT NULL THEN CONCAT('EM-FIS-',YEAR(t.inicio),'-',t.id) END FolioFiscalia,
                CASE WHEN t.id IS NOT NULL THEN {DatosRelacionales.RespuestaFiscalia} END Datos
            FROM base b
            LEFT JOIN fiscalia.seguimiento d ON d.registro=b.id
                AND (@ambos=1 OR d.tipo=CASE WHEN @nacional=1 THEN 'F' ELSE 'E' END)
            LEFT JOIN fiscalia.respuesta s ON s.registro=b.id AND s.tipo=d.tipo AND s.vigente=1
            LEFT JOIN fiscalia.entrega t ON s.entrega=t.id AND t.vigente=1 AND (@nacional=1 OR t.entidad=@asignada)
            WHERE (@ambos=1 OR d.tipo IS NOT NULL) AND (@fiscalia IS NULL OR d.tipo=@fiscalia)
            ORDER BY b.Entidad,b.Corporacion,b.Entrega,b.fila,d.tipo
            """,Alcance(inicio,entidad,corporacion,anio,mes,quincena,fiscalia),commandTimeout:180);
        var busqueda=texto?.Trim();
        var comparador=System.Globalization.CultureInfo.GetCultureInfo("es-MX").CompareInfo;
        var filas=registros.Select((r, indice)=>SeguimientoExcel.Proyectar(r, indice, true)).Where(fila=>string.IsNullOrEmpty(busqueda) || fila.Any(valor=>
            comparador.IndexOf(valor ?? "",busqueda,System.Globalization.CompareOptions.IgnoreCase |
                System.Globalization.CompareOptions.IgnoreNonSpace)>=0)).ToList();
        if(!excel) return Ok(new {columnas=SeguimientoExcel.Columnas,filas});
        if(filas.Count > XLHelper.MaxRowNumber - 2) return BadRequest(new {mensaje="Seleccione una entidad para reducir el número de registros."});
        return File(SeguimientoExcel.Crear(filas),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    }
}
