using ClosedXML.Excel;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public sealed class PlantillaFiscaliaService(SqlConnectionFactory factory)
{
    public static bool TieneAcceso(UsuarioInfo usuario) => usuario.Rol == "SUPER_USUARIO"
        || (usuario.Rol == "FISCALIA" && (usuario.Ambito == "NACIONAL"
            || (usuario.Ambito == "ESTATAL" && usuario.Entidad is >= 1 and <= 32)));

    internal static bool EsNacional(UsuarioInfo usuario) =>
        usuario.Ambito == "NACIONAL" || (usuario.Rol == "SUPER_USUARIO" && usuario.Entidad is null);

    private static object Alcance(UsuarioInfo usuario) => new
    {
        Nacional = EsNacional(usuario),
        usuario.Entidad
    };

    private const string Elegibles = """
        c.estado = 'CONFIRMADA' AND c.vigente = 1
        AND c.reabierta = 0 AND r.estado_cruce='LOCALIZADO'
        AND (@Nacional = 1 OR r.entidad = @Entidad)
        """;

    internal const string LeerBandera =
        "SELECT actualizaciones_permitidas FROM fiscalia.configuracion WHERE id=1";
    private const string AnioVigente =
        "YEAR(SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time (Mexico)')";
    private const string AmbitoEntrega =
        "((@Nacional=1 AND entidad IS NULL) OR (@Nacional=0 AND entidad=@Entidad))";
    private const string AmbitoRespuesta =
        "((@Nacional=1 AND t.entidad IS NULL) OR (@Nacional=0 AND t.entidad=@Entidad))";
    private static readonly string OrigenVigente = $"""
        FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON r.id_carga=c.id
        JOIN fiscalia.seguimiento d ON d.registro=r.id AND d.tipo=CASE WHEN @Nacional=1 THEN 'F' ELSE 'E' END
        LEFT JOIN fiscalia.respuesta s ON s.registro=r.id AND s.vigente=1 AND s.tipo=d.tipo
        LEFT JOIN fiscalia.entrega t ON t.id=s.entrega
        """;
    private static readonly string Incluir = $"""
        {Elegibles} AND (s.entrega IS NULL OR ({AmbitoRespuesta} AND YEAR(c.periodo_inicio)={AnioVigente}))
        """;

    public async Task<object> AvisosAsync(UsuarioInfo usuario, long desde)
    {
        await using var db = await factory.AbrirAsync();
        var datos = await db.QuerySingleAsync<(long Total, long Ultimo)>($"""
            SELECT COUNT_BIG(*), COALESCE(MAX(a.id), CAST(0 AS bigint))
            FROM fiscalia.aviso_recarga a JOIN fiscalia.entrega t ON t.id=a.entrega
            WHERE a.id>@desde AND {AmbitoRespuesta}
            """, new { desde, Nacional = EsNacional(usuario), usuario.Entidad });
        return new { datos.Total, Ultimo = datos.Ultimo.ToString() };
    }

    public async Task<object> CatalogosAsync(UsuarioInfo usuario)
    {
        await using var db = await factory.AbrirAsync();
        using var datos = await db.QueryMultipleAsync($"""
            {LeerBandera};
            SELECT COUNT_BIG(*) {OrigenVigente} WHERE {Incluir};
            SELECT {CamposEntrega} FROM fiscalia.entrega
            WHERE vigente=1 AND {AmbitoEntrega} ORDER BY id DESC;
            """, Alcance(usuario));
        return new
        {
            federal = EsNacional(usuario),
            actualizacionesPermitidas = await datos.ReadSingleAsync<bool>(),
            disponibles = await datos.ReadSingleAsync<long>(),
            entregas = (await datos.ReadAsync<Entrega>()).Select(e=>new {
                e.Id,e.Folio,fecha=DateTime.SpecifyKind(e.Fecha,DateTimeKind.Utc),e.Registros
            })
        };
    }

    public async Task<byte[]?> DescargarAsync(UsuarioInfo usuario)
    {
        var datos = await ObtenerDatosAsync(usuario, incluirRnd: true);
        if(datos.Filas.Count == 0) return null;
        var archivo = Crear(datos.Filas, datos.Opciones, acumulada: true, actualizaciones: datos.Actualizaciones, federal: EsNacional(usuario));
        await using var db = await factory.AbrirAsync();
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario, accion) VALUES(@id, 'DESCARGAR_PLANTILLA_FISCALIA');", new { id = usuario.Id });
        return archivo;
    }

    public async Task<(List<FilaInformePr> Filas, List<Opcion> Opciones, bool Actualizaciones)> ObtenerDatosAsync(UsuarioInfo usuario, bool incluirRnd = false)
    {
        await using var db = await factory.AbrirAsync();
        return await LeerAsync(usuario, db, null, incluirRnd);
    }

    private static async Task<(List<FilaInformePr> Filas, List<Opcion> Opciones, bool Actualizaciones)> LeerAsync(
        UsuarioInfo usuario, Microsoft.Data.SqlClient.SqlConnection db, System.Data.Common.DbTransaction? tx, bool incluirRnd = false)
    {
        using var datos = await db.QueryMultipleAsync($"""
            {LeerBandera};
            SELECT TOP ({XLHelper.MaxRowNumber - 1}) r.estado_cruce AS EstadoCruce, r.id AS IdRegistro,
                c.periodo_inicio AS PeriodoInicio, c.periodo_fin AS PeriodoFin,
                c.folio AS FolioEntrega, i.nombre AS Corporacion, r.folio_rnd AS FolioRnd,
                r.fecha_detencion AS FechaDetencion, r.nombre_detenido AS NombreDetenido,
                e.nombre AS Entidad, r.autoridad_puesta AS AutoridadPuesta,
                CASE WHEN r.tipo_fuero = 'FF' THEN 'Federal' ELSE 'Común' END AS Fuero,
                {(incluirRnd ? DatosRelacionales.CoincidenciasRnd : "NULL")} AS Coincidencias,
                s.entrega AS VersionFiscalia, aviso.id AS AvisoFiscalia, CASE WHEN s.entrega IS NOT NULL THEN {DatosRelacionales.RespuestaFiscalia} END AS RespuestaFiscalia
            {OrigenVigente}
            JOIN catalogo.institucion i ON i.codigo=c.institucion
            JOIN catalogo.entidad e ON e.id=r.entidad
            OUTER APPLY (
                SELECT TOP (1) a.id FROM fiscalia.aviso_recarga a JOIN fiscalia.entrega av ON av.id=a.entrega WHERE a.registro=r.id AND ((@Nacional=1 AND av.entidad IS NULL) OR av.entidad=@Entidad)
                ORDER BY a.id DESC
            ) aviso
            WHERE {Incluir}
            ORDER BY CASE WHEN s.entrega IS NULL THEN 0 ELSE 1 END, c.periodo_inicio, r.id;
            SELECT grupo AS Grupo, id AS Id, descripcion AS Descripcion FROM catalogo.opcion_ministerial
            WHERE activo=1 AND (grupo <> 'DESCRIPCION_CONCLUSION' OR id BETWEEN 1 AND 13)
            ORDER BY grupo,id;
            """, Alcance(usuario), transaction: tx, commandTimeout: 180);
        var actualizaciones = await datos.ReadSingleAsync<bool>();
        var filas = (await datos.ReadAsync<FilaInformePr>()).ToList();
        if(filas.Count > XLHelper.MaxRowNumber - 2)
            throw new ArgumentException("El histórico supera el límite de filas de una plantilla Excel.");
        return (filas, (await datos.ReadAsync<Opcion>()).ToList(), actualizaciones);
    }

    public sealed record Entrega(long Id, DateTime Inicio, DateTime Fin, DateTime Fecha, int Recibidos, int NoRecibidos, byte? Entidad, bool Acumulada = false)
    {
        public int Omitidos { get; init; }
        public int Registros => Recibidos + NoRecibidos;
        public string? Alcance { get; init; }
        public string Folio => $"EM-FIS-{Inicio:yyyy}-{Id}";
    }

    private const string CamposEntrega = "id, inicio, fin, fecha, recibidos, no_recibidos AS NoRecibidos, entidad, acumulada";

    public async Task<Entrega?> AcuseAsync(UsuarioInfo usuario, long id)
    {
        await using var db = await factory.AbrirAsync();
        var entrega = await db.QuerySingleOrDefaultAsync<Entrega>($"SELECT {CamposEntrega} FROM fiscalia.entrega WHERE id=@id AND vigente=1 AND (@super=1 OR (@nacional=1 AND entidad IS NULL) OR (@nacional=0 AND entidad=@entidad))",
            new { id, super = usuario.Rol == "SUPER_USUARIO", nacional = EsNacional(usuario), usuario.Entidad });
        if(entrega == null) return null;
        var alcance = await db.QuerySingleAsync<string?>($"""
            SELECT CONCAT(CASE WHEN e.historica=1 THEN N'Histórico · ' ELSE N'' END,
                CASE WHEN e.entidad IS NULL THEN N'FGR · ' ELSE N'Estatal · ' END,
                COALESCE({DatosRelacionales.EntidadesEntregaFiscalia},n.nombre))
            FROM fiscalia.entrega e LEFT JOIN catalogo.entidad n ON n.id=e.entidad WHERE e.id=@id;
            """, new { id });
        return entrega with { Alcance = alcance };
    }

    public async Task<(Entrega? Entrega, ValidacionFiscalia Revision)> ConfirmarAsync(UsuarioInfo usuario, XLWorkbook libro)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @resultado int;
            EXEC @resultado=sys.sp_getapplock @Resource='EM-FISCALIA-ACUMULADA', @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=30000;
            SELECT @resultado;
            """, transaction: tx, commandTimeout: 40);
        if(bloqueo < 0)
        {
            var espera = new ValidacionFiscalia(0);
            espera.Errores.Add(new(null, "Entrega", "Hay otra confirmación en curso. Intente nuevamente."));
            return (null, espera);
        }

        var (filas, opciones, actualizaciones) = await LeerAsync(usuario, db, tx);
        var revision = ValidacionFiscalia.Revisar(libro, filas, opciones, acumulada: true, actualizaciones: actualizaciones, federal: EsNacional(usuario));
        if(revision.Errores.Count != 0) return (null, revision);
        var procesadas = filas.Where(f => revision.Respuestas.ContainsKey(f.IdRegistro)).ToList();
        var inicio = procesadas.Min(f => f.PeriodoInicio);
        var fin = procesadas.Max(f => f.PeriodoFin);
        byte? entidad = EsNacional(usuario) ? null : usuario.Entidad;
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(revision.Respuestas);
        var huella = System.Security.Cryptography.SHA256.HashData(json);
        var entrega = await db.QuerySingleAsync<Entrega>($"""
            INSERT fiscalia.entrega(inicio,fin,entidad,usuario,recibidos,no_recibidos,huella,acumulada)
            VALUES(@inicio,@fin,@entidad,@usuario,@recibidos,@noRecibidos,@huella,1);
            SELECT {CamposEntrega} FROM fiscalia.entrega WHERE id=SCOPE_IDENTITY();
            """, new { inicio, fin, entidad, usuario = usuario.Id, revision.Recibidos, revision.NoRecibidos, huella }, tx);
        var tipo = entidad == null ? "F" : "E";
        foreach(var lote in procesadas.Where(f => f.VersionFiscalia.HasValue).Select(f => f.IdRegistro).Chunk(1000))
            await db.ExecuteAsync("UPDATE fiscalia.respuesta SET vigente=0 WHERE vigente=1 AND tipo=@tipo AND registro IN @lote", new { lote, tipo }, tx);
        await GuardarAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, entrega.Id, tipo, revision.Respuestas);
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion) VALUES(@Id,'CONFIRMAR_ENTREGA_FISCALIA')", new { usuario.Id }, tx);
        await tx.CommitAsync();
        return (entrega with { Omitidos = revision.Omitidos }, revision);
    }

    internal static async Task GuardarAsync(Microsoft.Data.SqlClient.SqlConnection db,
        Microsoft.Data.SqlClient.SqlTransaction tx, long entrega, string destinoFiscalia,
        IReadOnlyDictionary<long,Dictionary<string,string>> respuestas)
    {
        using var tabla = new System.Data.DataTable();
        using var medidas = new System.Data.DataTable();
        foreach(var destino in new[] { tabla, medidas })
        {
            destino.Columns.Add("entrega", typeof(long));
            destino.Columns.Add("registro", typeof(long));
        }
        (string Columna, string Encabezado, Type Tipo)[] columnas =
        [
            ("recibido_por_fiscalia", "RECIBIDO POR FISCALÍA", typeof(bool)),
            ("libertad_ministerial", "LIBERTAD MINISTERIAL", typeof(bool)),
            ("motivo_libertad", "MOTIVO LIBERTAD", typeof(string)),
            ("audiencia_inicial", "AUDIENCIA INICIAL", typeof(bool)),
            ("detencion_legal", "DETENCIÓN LEGAL", typeof(bool)),
            ("motivo_detencion_ilegal", "MOTIVO DETENCIÓN ILEGAL", typeof(string)),
            ("vinculacion_proceso", "VINCULACIÓN A PROCESO", typeof(bool)),
            ("motivo_no_vinculacion", "MOTIVO NO VINCULACIÓN", typeof(string)),
            ("prision_preventiva", "PRISIÓN PREVENTIVA", typeof(bool)),
            ("masc", "MASC", typeof(bool)),
            ("procedimiento_abreviado", "PROCEDIMIENTO ABREVIADO", typeof(bool)),
            ("inicio_juicio_oral", "INICIO DE JUICIO ORAL", typeof(bool)),
            ("situacion_conclusion", "SITUACIÓN O CONCLUSIÓN DEL PROCESO", typeof(string)),
            ("nombre_fgr", "NOMBRE EN FGR", typeof(string)),
            ("control_detencion", "CONTROL DE DETENCIÓN", typeof(bool)),
            ("cumplimiento_masc", "CUMPLIMIENTO MASC", typeof(string)),
            ("proceso_concluido", "PROCESO CONCLUIDO", typeof(bool)),
            ("motivo_no_conclusion", "MOTIVO DE NO CONCLUSIÓN", typeof(string)),
            ("otro_motivo", "OTRO MOTIVO DE NO CONCLUSIÓN", typeof(string)),
            ("legal_original", "LEGAL ORIGINAL", typeof(string)),
            ("vinculacion_original", "VINCULACIÓN ORIGINAL", typeof(string)),
            ("juicio_original", "JUICIO ORIGINAL", typeof(string)),
            ("comentarios", "COMENTARIOS", typeof(string))
        ];
        foreach(var (columna, _, tipo) in columnas) tabla.Columns.Add(columna, tipo);
        tabla.Columns.Add("tipo", typeof(string));
        tabla.Columns.Add("incompetencia", typeof(string));
        tabla.Columns.Add("audiencia_pendiente", typeof(bool));
        tabla.Columns.Add("fecha_cumplimiento", typeof(DateTime));
        medidas.Columns.Add("orden", typeof(int));
        medidas.Columns.Add("medida", typeof(string));
        foreach(var (registro, datos) in respuestas)
        {
            var fila = tabla.NewRow();
            fila["entrega"] = entrega;
            fila["registro"] = registro;
            fila["tipo"] = destinoFiscalia;
            var recibido = datos["RECIBIDO POR FISCALÍA"];
            if(recibido == FiscaliaFederal.Fuero) fila["incompetencia"] = "FUERO";
            if(recibido == FiscaliaFederal.Interna) fila["incompetencia"] = "INTERNA";
            if(datos.GetValueOrDefault("AUDIENCIA INICIAL") == FiscaliaFederal.Pendiente)
                fila["audiencia_pendiente"] = true;
            if(datos.TryGetValue("FECHA DE CUMPLIMIENTO MASC", out var fecha))
                fila["fecha_cumplimiento"] = DateTime.ParseExact(fecha, "dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);
            foreach(var (columna, encabezado, tipo) in columnas)
            {
                if(datos.TryGetValue(encabezado, out var valor))
                    if(tipo != typeof(bool)) fila[columna] = valor;
                    else if(valor is "Sí" or "No" || columna == "recibido_por_fiscalia") fila[columna] = valor == "Sí";
            }
            tabla.Rows.Add(fila);
            if(datos.TryGetValue("MEDIDA CAUTELAR", out var lista))
            {
                var opcionesMedida = lista.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for(var i = 0; i < opcionesMedida.Length; i++)
                    medidas.Rows.Add(entrega, registro, i + 1, opcionesMedida[i]);
            }
        }
        await DatosRelacionales.CopiarAsync(db, tx, tabla, "fiscalia.respuesta");
        await DatosRelacionales.CopiarAsync(db, tx, medidas, "fiscalia.respuesta_medida");
        if(destinoFiscalia=="F")
            await db.ExecuteAsync("""
                INSERT fiscalia.destino(folio,id_detenido,id_detencion,tipo,origen)
                SELECT m.folio,m.id_detenido,m.id_detencion,'E','INCOMPETENCIA'
                FROM fiscalia.respuesta s JOIN primer_respondiente.coincidencia_rnd m ON m.registro=s.registro AND m.orden=1
                WHERE s.entrega=@entrega AND s.incompetencia='FUERO' AND NOT EXISTS (
                    SELECT 1 FROM fiscalia.destino d WITH(UPDLOCK,HOLDLOCK)
                    WHERE d.folio=m.folio AND d.id_detenido=m.id_detenido AND d.id_detencion=m.id_detencion AND d.tipo='E');
                """, new { entrega }, tx);
    }

    public sealed class Opcion
    {
        public int Id { get; set; }
        public string Grupo { get; set; } = "";
        public string Descripcion { get; set; } = "";
    }

    internal static string VersionPlantilla(FilaInformePr fila) =>
        fila.VersionFiscalia?.ToString() ?? (fila.AvisoFiscalia is long aviso ? $"R{aviso}" : "");

    internal static string[] ValoresPrecargados(FilaInformePr fila, bool federal = false)
    {
        var datos = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,string>>(fila.RespuestaFiscalia ?? "{}") ?? [];
        return (federal ? FiscaliaFederal.Campos : Respuesta).Select(campo => datos.GetValueOrDefault(campo, "").Trim()).ToArray();
    }

    internal static readonly string[] Origen = ["INICIO ENTREGA", "FIN ENTREGA", "FOLIO ENTREGA", "CORPORACIÓN", "FOLIO RND INFORMADO", "FECHA DETENCIÓN", "NOMBRE INFORMADO", "ENTIDAD DETENCIÓN", "AUTORIDAD PUESTA", "FUERO"];
    internal static readonly string[] Respuesta = ["RECIBIDO POR FISCALÍA", "LIBERTAD MINISTERIAL", "MOTIVO LIBERTAD", "AUDIENCIA INICIAL", "DETENCIÓN LEGAL", "MOTIVO DETENCIÓN ILEGAL", "VINCULACIÓN A PROCESO", "MOTIVO NO VINCULACIÓN", "PRISIÓN PREVENTIVA", "MEDIDA CAUTELAR", "MASC", "PROCEDIMIENTO ABREVIADO", "INICIO DE JUICIO ORAL", "SITUACIÓN O CONCLUSIÓN DEL PROCESO", "COMENTARIOS"];
    internal static readonly int[] Binarias = [11, 12, 14, 15, 17, 19, 21, 22, 23];
    internal static readonly (string Grupo, int Columna)[] Grupos = [("MOTIVOS_LIBERTAD", 13), ("DETENCION_ILEGAL", 16), ("MOTIVO_NO_VINCULACION", 18), ("MEDIDA_CAUTELAR", 20), ("DESCRIPCION_CONCLUSION", 24)];

    public static byte[] Crear(IReadOnlyList<FilaInformePr> filas, IReadOnlyList<Opcion> opciones, long revision = 0, bool acumulada = false, bool actualizaciones = false, bool federal = false)
    {
        var campos = federal ? FiscaliaFederal.Campos : Respuesta;
        var referencia = Origen.Length + campos.Length + 13;
        using var libro = new XLWorkbook();
        if(revision > 0) libro.Properties.Keywords = $"EM-FISCALIA-{revision}";
        var hoja = libro.AddWorksheet("Seguimiento");
        hoja.Range(1, 1, 1, Origen.Length).Merge().Value = "DATOS REPORTADOS POR PRIMER RESPONDIENTE";
        hoja.Range(1, Origen.Length + 1, 1, Origen.Length + campos.Length).Merge().Value = federal ? "SEGUIMIENTO FEDERAL · FGR" : "SEGUIMIENTO ESTATAL · CAMPOS PARA LLENAR";
        var ultimaRespuesta = Origen.Length + campos.Length;
        string[] camposRnd = ["Folio RND localizado", "ID de persona detenida", "ID de detención", "Nombre en RND",
            "Fecha de detención en RND", "Entidad en RND", "Municipio en RND", "Fuero en RND",
            "ID de puesta a disposición", "Autoridad en RND", "Motivo de detención", "Tipo de detención"];
        var encabezados = Origen.Concat(campos).Concat(camposRnd).ToArray();
        hoja.Range(1, ultimaRespuesta + 1, 1, encabezados.Length).Merge().Value = "REGISTRO NACIONAL DE DETENCIONES — DATOS PRECARGADOS";
        EstiloExcel.Banda(hoja.Range(1, ultimaRespuesta + 1, 2, encabezados.Length), EstiloExcel.Dorado);
        for(var i = 0; i < encabezados.Length; i++) hoja.Cell(2, i + 1).Value = encabezados[i];
        if(acumulada)
        {
            hoja.Cell(2, referencia).Value = "REFERENCIA";
            hoja.Cell(2, referencia + 1).Value = "VERSIÓN";
            hoja.Column(referencia).Hide();
            hoja.Column(referencia + 1).Hide();
        }
        var numero = 3;
        foreach(var r in filas)
        {
            hoja.Cell(numero, 1).Value = r.PeriodoInicio; hoja.Cell(numero, 2).Value = r.PeriodoFin;
            hoja.Cell(numero, 3).Value = r.FolioEntrega; hoja.Cell(numero, 4).Value = r.Corporacion;
            hoja.Cell(numero, 5).Value = r.FolioRnd; hoja.Cell(numero, 6).Value = r.FechaDetencion;
            hoja.Cell(numero, 7).Value = r.NombreDetenido; hoja.Cell(numero, 8).Value = r.Entidad;
            hoja.Cell(numero, 9).Value = r.AutoridadPuesta; hoja.Cell(numero, 10).Value = r.Fuero;
            var cruces = System.Text.Json.JsonSerializer.Deserialize<List<CoincidenciaRnd>>(r.Coincidencias ?? "[]") ?? [];
            Func<CoincidenciaRnd, string?>[] valoresRnd = [
                c => c.Folio, c => c.IdDetenido, c => c.IdDetencion, c => c.NombrePr,
                c => c.FechaDetencion?.ToString("dd/MM/yyyy"), c => c.Entidad, c => c.Municipio,
                c => c.Fuero, c => c.IdPuesta, c => c.Autoridad, c => c.Motivo, c => c.Tipo
            ];
            for(var colRnd = 0; colRnd < valoresRnd.Length; colRnd++)
                hoja.Cell(numero, ultimaRespuesta + colRnd + 1).Value = string.Join("\n", cruces.Select(valoresRnd[colRnd]));
            if(acumulada)
            {
                hoja.Cell(numero, referencia).Value = r.IdRegistro.ToString();
                hoja.Cell(numero, referencia + 1).Value = VersionPlantilla(r);
                var respuesta = ValoresPrecargados(r, federal);
                for(var colRespuesta = 0; colRespuesta < respuesta.Length; colRespuesta++)
                    hoja.Cell(numero, Origen.Length + colRespuesta + 1).Value = respuesta[colRespuesta];
            }
            numero++;
        }
        var ultima = Math.Max(3, numero - 1);
        EstiloExcel.Banda(hoja.Range(1, 1, 2, Origen.Length), EstiloExcel.Guinda);
        EstiloExcel.Banda(hoja.Range(1, 11, 2, ultimaRespuesta), EstiloExcel.Verde);
        hoja.SheetView.FreezeRows(2);
        var captura = hoja.Range(3, 11, ultima, ultimaRespuesta);
        captura.Style.Fill.BackgroundColor = EstiloExcel.Captura;
        var colorLinea = EstiloExcel.Borde;
        captura.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        captura.Style.Border.InsideBorderColor = colorLinea;
        captura.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        captura.Style.Border.OutsideBorderColor = colorLinea;
        hoja.Columns().Width = 25;
        hoja.Column(7).Width = 42; hoja.Column(9).Width = 45;
        hoja.RangeUsed()!.Style.Alignment.WrapText = true;
        hoja.Row(1).Height = 30; hoja.Row(2).Height = 45;
        foreach(var columna in new[] { 1, 2, 6 }) hoja.Column(columna).Style.DateFormat.Format = "dd/MM/yyyy";
        hoja.Range(2, 1, ultima, acumulada ? referencia + 1 : encabezados.Length).SetAutoFilter();
        foreach(var columna in federal ? FiscaliaFederal.Binarias : Binarias)
        {
            var validacion = hoja.Range(3, columna, ultima, columna).CreateDataValidation();
            validacion.List("\"Sí,No\"", true);
            validacion.ShowErrorMessage = false;
        }
        var catalogos = libro.AddWorksheet("Catálogos");
        var col = 1;
        foreach(var (grupo, destino) in federal ? Array.Empty<(string,int)>() : Grupos)
        {
            catalogos.Cell(1, col).Value = grupo;
            var lista = opciones.Where(o => o.Grupo == grupo).ToList();
            for(var j = 0; j < lista.Count; j++) catalogos.Cell(j + 2, col).Value = lista[j].Descripcion;
            if(lista.Count > 0)
            {
                var validacion = hoja.Range(3, destino, ultima, destino).CreateDataValidation();
                validacion.List(catalogos.Range(2, col, lista.Count + 1, col), true);
                validacion.ShowErrorMessage = false;
            }
            col++;
        }
        if(federal)
        {
            foreach(var (destino, valores) in FiscaliaFederal.Listas)
            {
                catalogos.Cell(1, col).Value = campos[destino - 11];
                for(int j=0; j<valores.Length; j++) catalogos.Cell(j+2,col).Value=valores[j];
                hoja.Range(3,destino,ultima,destino).CreateDataValidation().List(catalogos.Range(2,col,valores.Length+1,col),true);
                col++;
            }
            hoja.Column(24).Style.DateFormat.Format = "dd/MM/yyyy";
        }
        EstiloExcel.Encabezado(catalogos, col - 1);
        catalogos.Columns().Width = 65; catalogos.RangeUsed()!.Style.Alignment.WrapText = true;
        if(acumulada && !actualizaciones)
            for(var i = 0; i < filas.Count; i++)
            {
                if(!filas[i].VersionFiscalia.HasValue) continue;
                hoja.Range(i + 3, 11, i + 3, ultimaRespuesta).Style.Fill.BackgroundColor = EstiloExcel.Bloqueado;
            }
        var guia = libro.AddWorksheet("Instrucciones");
        string[] instrucciones = ["Plantilla de seguimiento de fiscalía", "Complete únicamente los campos verdes de Seguimiento. Conserve los datos reportados y todas las filas, incluso folios repetidos.", "Las fechas deben capturarse como fechas de Excel: dd/mm/aaaa. Seleccione los motivos y medidas en las listas de Catálogos.", "La plantilla incluye sólo entregas confirmadas y vigentes del periodo seleccionado, localizadas en RND y dentro del alcance territorial de su usuario. No incluye faltas administrativas ni registros no localizados o pendientes.", "Los datos originales se conservan como fueron reportados; el folio informado puede estar vacío aunque la persona haya sido localizada por nombre y fecha.", "Responda Sí o No para cada detención. Si no se recibió, deje vacías las etapas del proceso. Si se recibió, responda las preguntas y motivos de la etapa aplicable. Para registrar varias medidas, separe las opciones con punto y coma. Guarde el Excel y seleccione Validar respuestas en el sistema."];
        if(acumulada) instrucciones = [
            "Plantilla acumulada de Fiscalía",
            "Incluye todos los registros pendientes y las respuestas ya registradas del año en curso para este ámbito.",
            "Puede dejar filas nuevas completamente en blanco. Complete Sí o No y los campos que correspondan en las filas que desea entregar.",
            actualizaciones ? "Se permite corregir las respuestas precargadas mientras permanezca activa la autorización." :
                "Las respuestas precargadas aparecen en gris y sus cambios se rechazan mientras la autorización esté desactivada.",
            "Si recibió la detención, continúe hasta la etapa que corresponda. Registre el motivo si hubo libertad ministerial, si la detención fue ilegal o si no hubo vinculación. Si no hubo prisión preventiva, seleccione al menos una medida cautelar distinta de prisión preventiva.",
            "De MASC a Comentarios, los campos son opcionales. Cuando se alcance la vinculación, la conclusión informada debe estar en el catálogo y ser consistente con el procedimiento abreviado y el juicio oral.",
            "Conserve los datos de origen y las referencias de la plantilla. Separe las medidas cautelares con punto y coma."
        ];
        if(federal)
        {
            instrucciones[0]="Plantilla acumulada de la Fiscalía General de la República";
            instrucciones[2]="Complete solo las filas que desea entregar. En Recibido por Fiscalía elija la respuesta de la lista.";
            instrucciones[4]="La incompetencia de fuero cierra el seguimiento federal y habilita el estatal si aún no existe. La incompetencia interna no lo transfiere.";
            instrucciones[5]="Complete las etapas aplicables. En Detención legal, Sí significa legal y No significa ilegal. Use día/mes/año para la fecha de cumplimiento.";
        }
        for(var j = 0; j < instrucciones.Length; j++) guia.Cell(j + 1, 1).Value = instrucciones[j];
        EstiloExcel.Encabezado(guia, 1, 30);
        guia.Column(1).Width = 110; guia.Column(1).Style.Alignment.WrapText = true;
        for(var j = 1; j <= instrucciones.Length; j++) guia.Row(j).Height = j == 1 ? 30 : 60;
        using var salida = new MemoryStream(); libro.SaveAs(salida); return salida.ToArray();
    }
}
