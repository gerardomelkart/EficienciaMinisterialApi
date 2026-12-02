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

    private static bool EsNacional(UsuarioInfo usuario) =>
        usuario.Ambito == "NACIONAL" || (usuario.Rol == "SUPER_USUARIO" && usuario.Entidad is null);

    private static object Alcance(UsuarioInfo usuario, DateTime? inicio = null, DateTime? fin = null) => new
    {
        Nacional = EsNacional(usuario),
        usuario.Entidad, inicio = inicio?.Date, fin = fin?.Date
    };

    private const string Elegibles = """
        c.estado = 'CONFIRMADA' AND c.vigente = 1
        AND c.reabierta = 0 AND r.estado_cruce='LOCALIZADO'
        AND (@Nacional = 1 OR r.entidad = @Entidad)
        """;

    // La otra fiscalía no puede absorber las filas reservadas para una recarga completa.
    private const string Reservada = """
        EXISTS (SELECT 1 FROM fiscalia.entrega f
            JOIN seguridad.reapertura a ON a.modulo IN ('FISCALIA_ORIGEN','FISCALIA_RND') AND a.folio=CONCAT('EM-FIS-',YEAR(f.inicio),'-',f.id)
            WHERE f.vigente=1 AND f.reabierta=1 AND f.inicio=c.periodo_inicio AND f.fin=c.periodo_fin
            AND ((@Nacional=1 AND f.entidad=r.entidad) OR
                (@Nacional=0 AND f.entidad IS NULL AND EXISTS (
                    SELECT 1 FROM fiscalia.respuesta s JOIN primer_respondiente.registro previo ON previo.id=s.registro
                    JOIN primer_respondiente.carga origen ON origen.id=previo.id_carga
                    WHERE s.entrega=f.id AND previo.entidad=r.entidad AND origen.institucion=c.institucion))))
        """;

    private static async Task<long> RevisionOrigenAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin,
        Microsoft.Data.SqlClient.SqlConnection db, System.Data.Common.DbTransaction tx)
    {
        using var datos = await db.QueryMultipleAsync("""
            SELECT f.id INTO #recarga FROM fiscalia.entrega f
            WHERE vigente=1 AND reabierta=1 AND inicio=@inicio AND fin=@fin
            AND ((@Nacional=1 AND entidad IS NULL) OR (@Nacional=0 AND entidad=@Entidad));
            SELECT TOP 1 c.folio FROM #recarga f JOIN fiscalia.respuesta s ON s.entrega=f.id
            JOIN primer_respondiente.registro r ON r.id=s.registro JOIN primer_respondiente.carga c ON c.id=r.id_carga
            WHERE c.vigente=1 AND c.reabierta=1;
            SELECT COALESCE(MAX(a.id),0) FROM #recarga f JOIN seguridad.reapertura a
            ON a.folio=CONCAT('EM-FIS-',YEAR(@inicio),'-',f.id) AND a.modulo IN ('FISCALIA_ORIGEN','FISCALIA_RND');
            DROP TABLE #recarga;
            """, Alcance(usuario,inicio,fin), tx);
        var pendiente = await datos.ReadFirstOrDefaultAsync<string>();
        var revision = await datos.ReadSingleAsync<long>();
        if(pendiente != null)
            throw new ArgumentException($"Primer Respondiente debe confirmar la corrección de {pendiente}. Después descargue la plantilla y presente la entrega completa.");
        return revision;
    }

    private const string Atendido = """
        EXISTS (SELECT 1 FROM fiscalia.respuesta s JOIN fiscalia.entrega t ON t.id=s.entrega
                WHERE s.registro=r.id AND t.vigente=1 AND t.reabierta=0)
        """;

    public async Task<object> CatalogosAsync(UsuarioInfo usuario)
    {
        if(!TieneAcceso(usuario)) throw new UnauthorizedAccessException();
        await using var db = await factory.AbrirAsync();
        var periodos = (await db.QueryAsync<PeriodoInfo>($"""
            SELECT DISTINCT c.periodo_inicio AS Inicio, c.periodo_fin AS Fin
            FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON r.id_carga = c.id
            WHERE {Elegibles} AND NOT {Reservada} AND NOT {Atendido} ORDER BY Inicio DESC;
            """, Alcance(usuario))).ToList();
        var entregas = (await db.QueryAsync<Entrega>($"SELECT {CamposEntrega} FROM fiscalia.entrega WHERE vigente=1 AND reabierta=0 AND ((@Nacional=1 AND entidad IS NULL) OR (@Nacional=0 AND entidad=@Entidad)) ORDER BY inicio DESC", Alcance(usuario))).ToList();
        var bloqueadas = await db.QueryAsync<PeriodoInfo>("SELECT inicio, fin FROM fiscalia.entrega WHERE vigente=1 AND reabierta=0 AND ((@Nacional=1 AND entidad IS NULL) OR (@Nacional=0 AND entidad=@Entidad))", Alcance(usuario));
        var confirmados = bloqueadas.Select(p => (p.Inicio, p.Fin)).ToHashSet();
        periodos.RemoveAll(p => confirmados.Contains((p.Inicio, p.Fin)));
        var enCorreccion = (await db.QueryAsync<PeriodoInfo>("""
            SELECT DISTINCT f.inicio, f.fin FROM fiscalia.entrega f
            JOIN fiscalia.respuesta s ON s.entrega=f.id
            JOIN primer_respondiente.registro r ON r.id=s.registro
            JOIN primer_respondiente.carga c ON c.id=r.id_carga
            WHERE f.vigente=1 AND f.reabierta=1 AND c.vigente=1 AND c.reabierta=1
            AND ((@Nacional=1 AND f.entidad IS NULL) OR (@Nacional=0 AND f.entidad=@Entidad))
            ORDER BY f.inicio DESC
            """, Alcance(usuario))).ToList();
        var pendientesOrigen = enCorreccion.Select(p => (p.Inicio,p.Fin)).ToHashSet();
        periodos.RemoveAll(p => pendientesOrigen.Contains((p.Inicio,p.Fin)));
        var avisos = await db.QueryAsync<(DateTime Inicio, DateTime Fin, long Revision)>("""
            SELECT f.inicio, f.fin, MAX(a.id) AS Revision FROM fiscalia.entrega f
            JOIN seguridad.reapertura a ON a.folio=CONCAT('EM-FIS-',YEAR(f.inicio),'-',f.id)
            WHERE f.vigente=1 AND f.reabierta=1 AND a.modulo='FISCALIA_RND'
            AND ((@Nacional=1 AND f.entidad IS NULL) OR (@Nacional=0 AND f.entidad=@Entidad))
            GROUP BY f.inicio, f.fin
            ORDER BY f.inicio DESC;
            """, Alcance(usuario));
        return new { periodos, entregas, enCorreccion, avisos = avisos
            .Where(p => !pendientesOrigen.Contains((p.Inicio,p.Fin)))
            .Select(p => new { p.Inicio, p.Fin, Revision = p.Revision.ToString() }) };
    }

    public async Task<(byte[]? Archivo, int Total)> DescargarAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin)
    {
        var (filas, opciones, revision) = await ObtenerDatosAsync(usuario, inicio, fin);
        filas.RemoveAll(f => f.Atendido);
        if(filas.Count == 0) return (null, 0);
        var archivo = Crear(filas, opciones, revision);
        await using var db = await factory.AbrirAsync();
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario, accion) VALUES(@id, 'DESCARGAR_PLANTILLA_FISCALIA');", new { id = usuario.Id });
        return (archivo, filas.Count);
    }

    public async Task<(List<FilaInformePr> Filas, List<Opcion> Opciones, long Revision)> ObtenerDatosAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin)
    {
        if(!TieneAcceso(usuario)) throw new UnauthorizedAccessException();
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync();
        var revision = await RevisionOrigenAsync(usuario, inicio, fin, db, tx);
        var datos = await LeerAsync(usuario, inicio, fin, db, tx);
        await tx.CommitAsync();
        return (datos.Filas, datos.Opciones, revision);
    }

    private async Task<(List<FilaInformePr> Filas, List<Opcion> Opciones)> LeerAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin,
        Microsoft.Data.SqlClient.SqlConnection db, System.Data.Common.DbTransaction? tx)
    {
        var filas = (await db.QueryAsync<FilaInformePr>($"""
            SELECT CAST(CASE WHEN {Atendido} THEN 1 ELSE 0 END AS bit) AS Atendido, r.estado_cruce AS EstadoCruce, r.id AS IdRegistro, c.periodo_inicio AS PeriodoInicio, c.periodo_fin AS PeriodoFin,
                c.folio AS FolioEntrega, i.nombre AS Corporacion, r.folio_rnd AS FolioRnd,
                r.fecha_detencion AS FechaDetencion, r.nombre_detenido AS NombreDetenido,
                e.nombre AS Entidad, r.autoridad_puesta AS AutoridadPuesta,
                CASE WHEN r.tipo_fuero = 'FF' THEN 'Federal' ELSE 'Común' END AS Fuero, {DatosRelacionales.CoincidenciasRnd} AS Coincidencias
            FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON r.id_carga = c.id
            JOIN catalogo.institucion i ON i.codigo = c.institucion
            JOIN catalogo.entidad e ON e.id = r.entidad
            WHERE {Elegibles} AND NOT {Reservada} AND c.periodo_inicio = @inicio AND c.periodo_fin = @fin
            ORDER BY c.institucion, r.entidad, c.folio, r.fila;
            """, Alcance(usuario, inicio, fin), transaction: tx, commandTimeout: 180)).ToList();
        if(filas.Count > XLHelper.MaxRowNumber - 2) throw new ArgumentException("Seleccione un periodo con menos registros para generar Excel.");
        var opciones = (await db.QueryAsync<Opcion>("""
            SELECT grupo AS Grupo, id AS Id, descripcion AS Descripcion FROM catalogo.opcion_ministerial
            WHERE activo = 1 AND (grupo <> 'DESCRIPCION_CONCLUSION' OR id BETWEEN 1 AND 13)
            ORDER BY grupo, id;
            """, transaction: tx)).ToList();
        return (filas, opciones);
    }

    public sealed record Entrega(long Id, DateTime Inicio, DateTime Fin, DateTime Fecha, int Recibidos, int NoRecibidos, byte? Entidad)
    {
        public int Omitidos { get; init; }
        public string Folio => $"EM-FIS-{Inicio:yyyy}-{Id}";
    }

    private const string CamposEntrega = "id, inicio, fin, fecha, recibidos, no_recibidos AS NoRecibidos, entidad";

    public async Task<Entrega?> EntregaPeriodoAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin)
    {
        await using var db = await factory.AbrirAsync();
        return await db.QuerySingleOrDefaultAsync<Entrega>($"SELECT {CamposEntrega} FROM fiscalia.entrega WHERE vigente=1 AND reabierta=0 AND inicio=@inicio AND fin=@fin AND ((@Nacional=1 AND entidad IS NULL) OR (@Nacional=0 AND entidad=@Entidad))",
            Alcance(usuario, inicio, fin));
    }

    public async Task<Entrega?> AcuseAsync(UsuarioInfo usuario, long id)
    {
        await using var db = await factory.AbrirAsync();
        return await db.QuerySingleOrDefaultAsync<Entrega>($"SELECT {CamposEntrega} FROM fiscalia.entrega WHERE id=@id AND vigente=1 AND reabierta=0 AND (@nacional=1 OR entidad=@entidad)",
            new { id, nacional = usuario.Rol == "SUPER_USUARIO" || usuario.Ambito == "NACIONAL", usuario.Entidad });
    }

    public async Task<(Entrega? Entrega, ValidacionFiscalia? Revision)> ConfirmarAsync(UsuarioInfo usuario, DateTime inicio, DateTime fin, XLWorkbook libro)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        byte? entidad = EsNacional(usuario) ? null : usuario.Entidad;
        var parametros = new { inicio = inicio.Date, fin = fin.Date, entidad };
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @resultado int;
            EXEC @resultado=sys.sp_getapplock @Resource=@recurso, @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=30000;
            SELECT @resultado;
            """, new { recurso = $"EM-FISCALIA-{inicio:yyyyMMdd}-{fin:yyyyMMdd}" }, tx, commandTimeout: 40);
        if (bloqueo < 0)
        {
            var espera = new ValidacionFiscalia(0);
            espera.Errores.Add(new(null, "Entrega", "Hay otra confirmación en curso. Intente nuevamente."));
            return (null, espera);
        }
        var previa = await db.QuerySingleOrDefaultAsync<Entrega>($"SELECT {CamposEntrega} FROM fiscalia.entrega WITH (UPDLOCK,HOLDLOCK) WHERE vigente=1 AND inicio=@inicio AND fin=@fin AND (entidad=@entidad OR (entidad IS NULL AND @entidad IS NULL))", parametros, tx);
        if(previa != null && !await db.ExecuteScalarAsync<bool>("SELECT reabierta FROM fiscalia.entrega WHERE id=@Id", previa, tx)) return (null, null);
        var origen = await RevisionOrigenAsync(usuario, inicio, fin, db, tx);
        var (filas, opciones) = await LeerAsync(usuario, inicio, fin, db, tx);
        var revision = ValidacionFiscalia.Revisar(libro, filas, opciones, origen);
        if(filas.Count == 0 || revision.Errores.Count != 0) return (null, revision);
        var json = System.Text.Json.JsonSerializer.Serialize(revision.Respuestas);
        var huella = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json));
        if(previa != null)
        {
            var anterior = await db.QuerySingleAsync<byte[]>("SELECT huella FROM fiscalia.entrega WHERE id=@Id", previa, tx);
            if(origen == 0 && anterior.SequenceEqual(huella))
            {
                revision.Errores.Add(new(null, "Entrega", "Las respuestas son idénticas a la entrega vigente. Cargue la corrección."));
                return (null, revision);
            }
            await db.ExecuteAsync("UPDATE fiscalia.entrega SET vigente=0,reabierta=0 WHERE id=@Id", previa, tx);
        }
        var entrega = await db.QuerySingleAsync<Entrega>($"""
            INSERT fiscalia.entrega(inicio,fin,entidad,usuario,recibidos,no_recibidos,huella)
            VALUES(@inicio,@fin,@entidad,@usuario,@recibidos,@noRecibidos,@huella);
            SELECT {CamposEntrega} FROM fiscalia.entrega WHERE id=SCOPE_IDENTITY();
            """, new { parametros.inicio, parametros.fin, entidad, usuario = usuario.Id, revision.Recibidos, revision.NoRecibidos, huella }, tx);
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
            ("comentarios", "COMENTARIOS", typeof(string))
        ];
        foreach(var (columna, _, tipo) in columnas) tabla.Columns.Add(columna, tipo);
        medidas.Columns.Add("orden", typeof(int));
        medidas.Columns.Add("medida", typeof(string));
        foreach(var (registro, datos) in revision.Respuestas)
        {
            var fila = tabla.NewRow();
            fila["entrega"] = entrega.Id;
            fila["registro"] = registro;
            foreach(var (columna, encabezado, tipo) in columnas)
            {
                if(datos.TryGetValue(encabezado, out var valor))
                    fila[columna] = tipo == typeof(bool) ? valor == "Sí" : valor;
            }
            tabla.Rows.Add(fila);
            if(datos.TryGetValue("MEDIDA CAUTELAR", out var lista))
            {
                var opcionesMedida = lista.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for(var i = 0; i < opcionesMedida.Length; i++)
                    medidas.Rows.Add(entrega.Id, registro, i + 1, opcionesMedida[i]);
            }
        }
        await DatosRelacionales.CopiarAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, tabla, "fiscalia.respuesta");
        await DatosRelacionales.CopiarAsync(db, (Microsoft.Data.SqlClient.SqlTransaction)tx, medidas, "fiscalia.respuesta_medida");
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion) VALUES(@Id,'CONFIRMAR_ENTREGA_FISCALIA')", new { usuario.Id }, tx);
        await tx.CommitAsync();
        return (entrega with { Omitidos = revision.Omitidos }, null);
    }

    public sealed class Opcion
    {
        public int Id { get; set; }
        public string Grupo { get; set; } = "";
        public string Descripcion { get; set; } = "";
    }

    internal static readonly string[] Origen = ["INICIO ENTREGA", "FIN ENTREGA", "FOLIO ENTREGA", "CORPORACIÓN", "FOLIO RND INFORMADO", "FECHA DETENCIÓN", "NOMBRE INFORMADO", "ENTIDAD DETENCIÓN", "AUTORIDAD PUESTA", "FUERO"];
    internal static readonly string[] Respuesta = ["RECIBIDO POR FISCALÍA", "LIBERTAD MINISTERIAL", "MOTIVO LIBERTAD", "AUDIENCIA INICIAL", "DETENCIÓN LEGAL", "MOTIVO DETENCIÓN ILEGAL", "VINCULACIÓN A PROCESO", "MOTIVO NO VINCULACIÓN", "PRISIÓN PREVENTIVA", "MEDIDA CAUTELAR", "MASC", "PROCEDIMIENTO ABREVIADO", "INICIO DE JUICIO ORAL", "SITUACIÓN O CONCLUSIÓN DEL PROCESO", "COMENTARIOS"];
    internal static readonly int[] Binarias = [11, 12, 14, 15, 17, 19, 21, 22, 23];
    internal static readonly (string Grupo, int Columna)[] Grupos = [("MOTIVOS_LIBERTAD", 13), ("DETENCION_ILEGAL", 16), ("MOTIVO_NO_VINCULACION", 18), ("MEDIDA_CAUTELAR", 20), ("DESCRIPCION_CONCLUSION", 24)];

    public static byte[] Crear(IReadOnlyList<FilaInformePr> filas, IReadOnlyList<Opcion> opciones, long revision = 0)
    {
        using var libro = new XLWorkbook();
        if(revision > 0) libro.Properties.Keywords = $"EM-FISCALIA-{revision}";
        var hoja = libro.AddWorksheet("Seguimiento");
        hoja.Range(1, 1, 1, Origen.Length).Merge().Value = "DATOS REPORTADOS POR PRIMER RESPONDIENTE";
        hoja.Range(1, Origen.Length + 1, 1, Origen.Length + Respuesta.Length).Merge().Value = "SEGUIMIENTO DE FISCALÍA — CAMPOS PARA LLENAR";
        var ultimaRespuesta = Origen.Length + Respuesta.Length;
        string[] camposRnd = ["Folio RND localizado", "ID de persona detenida", "ID de detención", "Nombre en RND",
            "Fecha de detención en RND", "Entidad en RND", "Municipio en RND", "Fuero en RND",
            "ID de puesta a disposición", "Autoridad en RND", "Motivo de detención", "Tipo de detención"];
        var encabezados = Origen.Concat(Respuesta).Concat(camposRnd).ToArray();
        hoja.Range(1, ultimaRespuesta + 1, 1, encabezados.Length).Merge().Value = "REGISTRO NACIONAL DE DETENCIONES — DATOS PRECARGADOS";
        hoja.Range(1, ultimaRespuesta + 1, 2, encabezados.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#785C36");
        for(var i = 0; i < encabezados.Length; i++) hoja.Cell(2, i + 1).Value = encabezados[i];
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
            numero++;
        }
        var ultima = Math.Max(3, numero - 1);
        hoja.Range(1, 1, 2, Origen.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#691c32");
        hoja.Range(1, 11, 2, ultimaRespuesta).Style.Fill.BackgroundColor = XLColor.FromHtml("#235b4e");
        hoja.Range(1, 1, 2, encabezados.Length).Style.Font.FontColor = XLColor.White;
        hoja.Range(1, 1, 2, encabezados.Length).Style.Font.Bold = true;
        var captura = hoja.Range(3, 11, ultima, ultimaRespuesta);
        captura.Style.Fill.BackgroundColor = XLColor.FromHtml("#eaf3ec");
        var colorLinea = XLColor.FromHtml("#abc1b4");
        captura.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        captura.Style.Border.InsideBorderColor = colorLinea;
        captura.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        captura.Style.Border.OutsideBorderColor = colorLinea;
        hoja.Columns().Width = 25;
        hoja.Column(7).Width = 42; hoja.Column(9).Width = 45;
        hoja.RangeUsed()!.Style.Alignment.WrapText = true;
        hoja.Row(1).Height = 30; hoja.Row(2).Height = 45;
        foreach(var columna in new[] { 1, 2, 6 }) hoja.Column(columna).Style.DateFormat.Format = "dd/MM/yyyy";
        hoja.Range(2, 1, ultima, encabezados.Length).SetAutoFilter();
        foreach(var columna in Binarias)
        {
            var validacion = hoja.Range(3, columna, ultima, columna).CreateDataValidation();
            validacion.List("\"Sí,No\"", true);
            validacion.ShowErrorMessage = false;
        }
        var catalogos = libro.AddWorksheet("Catálogos");
        var col = 1;
        foreach(var (grupo, destino) in Grupos)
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
        catalogos.Columns().Width = 65; catalogos.RangeUsed()!.Style.Alignment.WrapText = true;
        var guia = libro.AddWorksheet("Instrucciones");
        string[] instrucciones = ["Plantilla de seguimiento de fiscalía", "Complete únicamente los campos verdes de Seguimiento. Conserve los datos reportados y todas las filas, incluso folios repetidos.", "Las fechas deben capturarse como fechas de Excel: dd/mm/aaaa. Seleccione los motivos y medidas en las listas de Catálogos.", "La plantilla incluye sólo entregas confirmadas y vigentes del periodo seleccionado, localizadas en RND y dentro del alcance territorial de su usuario. No incluye faltas administrativas ni registros no localizados o pendientes.", "Los datos originales se conservan como fueron reportados; el folio informado puede estar vacío aunque la persona haya sido localizada por nombre y fecha.", "Responda Sí o No para cada detención. Si no se recibió, pase a comentarios. Si se recibió, complete las ocho preguntas binarias y los motivos aplicables. Para registrar varias medidas, separe las opciones con punto y coma. Guarde el Excel y seleccione Validar respuestas en el sistema."];
        for(var j = 0; j < instrucciones.Length; j++) guia.Cell(j + 1, 1).Value = instrucciones[j];
        guia.Column(1).Width = 110; guia.Column(1).Style.Alignment.WrapText = true;
        for(var j = 1; j <= instrucciones.Length; j++) guia.Row(j).Height = j == 1 ? 30 : 60;
        using var salida = new MemoryStream(); libro.SaveAs(salida); return salida.ToArray();
    }
}
