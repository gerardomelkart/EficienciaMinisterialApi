using System.Globalization;
using System.Data;
using System.Diagnostics;
using Dapper;
using Microsoft.Data.SqlClient;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public sealed class CruceRndService(IConfiguration configuration, ILogger<CruceRndService> logger)
{
    public static string? UltimaTabla(IEnumerable<string> tablas, DateTime hoy, bool fa = false)
    {
        var sufijo = fa ? "_fa" : "";
        return tablas.Where(t => t.Length == 20 + sufijo.Length && t.StartsWith("tablero_rnd_", StringComparison.Ordinal)
            && t.EndsWith(sufijo, StringComparison.Ordinal)
            && t.Substring(12, 8).All(char.IsAsciiDigit)
            && DateTime.TryParseExact(t.Substring(12, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha)
            && fecha <= hoy.Date).OrderDescending(StringComparer.Ordinal).FirstOrDefault();
    }

    public async Task<ResultadoCruceRnd> CruzarAsync(IReadOnlyList<RegistroCarga> registros)
    {
        var normal = await CruzarSerieAsync(registros, false);
        var pendientes = registros.Where(r => !normal.Filas.ContainsKey(r.Fila)).ToList();
        if(pendientes.Count == 0) return normal;
        var administrativas = await CruzarSerieAsync(pendientes, true);
        return normal with
        {
            Administrativas = administrativas.Filas,
            TablaFa = administrativas.Tabla,
            NombresConOtraFecha = normal.NombresConOtraFecha.Union(administrativas.NombresConOtraFecha).ToHashSet()
        };
    }

    private async Task<ResultadoCruceRnd> CruzarSerieAsync(IReadOnlyList<RegistroCarga> registros, bool fa)
    {
        var reloj = Stopwatch.StartNew();
        logger.LogInformation("Inicio cruce {Serie}: {Filas} filas", fa ? "RND_FA" : "RND", registros.Count);
        var cadena = configuration.GetConnectionString("RndDestino");
        if(string.IsNullOrWhiteSpace(cadena))
        {
            throw new InvalidOperationException("Configure ConnectionStrings__RndDestino para consultar las cargas diarias de RND.");
        }
        if(!new SqlConnectionStringBuilder(cadena).InitialCatalog.Equals("RND", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("RndDestino debe apuntar a la base RND del destino DBBridge.");
        }
        await using var db = new SqlConnection(cadena);
        await db.OpenAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
        // Mismo recurso y base de DBBridge: una carga no se consulta antes de su commit.
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=@recurso, @LockMode='Shared',
                @LockOwner='Transaction', @LockTimeout=30000;
            SELECT @r;
            """, new { recurso = fa ? "DBBridge_RND_FA" : "DBBridge_RND" }, transaction: tx, commandTimeout: 40);
        logger.LogInformation("Conexión y bloqueo {Serie}: {Ms} ms", fa ? "RND_FA" : "RND", reloj.ElapsedMilliseconds);
        if(bloqueo < 0) throw new InvalidOperationException("La carga diaria de RND está en proceso. Intente nuevamente.");
        var tablas = await db.QueryAsync<string>("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name LIKE 'tablero[_]rnd[_]%'", transaction: tx);
        var hoy = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Mexico_City").Date;
        var tabla = UltimaTabla(tablas, hoy, fa) ?? throw new InvalidOperationException("No existe una carga diaria válida para la serie RND solicitada en el destino.");
        var columnas = (await db.QueryAsync<string>("SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@objeto)", new { objeto = "dbo." + tabla }, tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] requeridas = ["FOLIO_DETENIDO", "ID_DETENIDO", "ID_DETENCION", "ID_PUESTA_DISPOSICION", "NOMBRE_PR", "APELLIDO_PATERNO_PR", "APELLIDO_MATERNO_PR", "NOMBRE_MP", "APELLIDO_PATERNO_MP", "APELLIDO_MATERNO_MP", "FECHA_DETENCION", "ENTIDAD_DETENCION", "NOMBRE_FISCALIA", "NOMBRE_FUERO"];
        // FA conserva nombres históricos en algunas tablas: DBBridge copia por posición.
        var equivalencias = new Dictionary<string, string>
        {
            ["NOMBRE_PR"] = "NOMBRE", ["APELLIDO_PATERNO_PR"] = "APELLIDO_PATERNO",
            ["APELLIDO_MATERNO_PR"] = "APELLIDO_MATERNO", ["ENTIDAD_DETENCION"] = "ENTIDAD"
        };
        var campos = new List<string>();
        foreach(var requerida in requeridas)
        {
            var origen = columnas.Contains(requerida) ? requerida
                : equivalencias.TryGetValue(requerida, out var anterior) && columnas.Contains(anterior) ? anterior : null;
            if(origen == null)
            {
                throw new InvalidOperationException($"La tabla {tabla} no tiene la columna requerida {requerida}.");
            }
            campos.Add($"[{origen}] AS [{requerida}]");
        }
        void CampoOpcional(string alias, params string[] nombres)
        {
            var origen = nombres.FirstOrDefault(columnas.Contains);
            campos.Add(origen == null ? $"CAST(NULL AS nvarchar(1)) AS [{alias}]" : $"CONVERT(nvarchar(max), [{origen}]) AS [{alias}]");
        }
        CampoOpcional("Municipio", "MUNICIPIO_DETENCION", "MUNICIPIO");
        CampoOpcional("Autoridad", "AUTORIDAD_PUESTA_DISPOSICION", "AUTORIDAD_PUESTA", "AUTORIDAD_DISPOSICION");
        CampoOpcional("Motivo", "MOTIVO_DETENCION");
        CampoOpcional("Tipo", "DESCRIPCION_DETENCION", "TIPO_DETENCION");
        CampoOpcional("Edad", "EDAD");
        campos.Add(columnas.Contains("FECHA_NACIMIENTO")
            ? "TRY_CONVERT(datetime2, [FECHA_NACIMIENTO]) AS FechaNacimiento"
            : "CAST(NULL AS datetime2) AS FechaNacimiento");
        CampoOpcional("Sexo", "SEXO");
        CampoOpcional("Nacionalidad", "NOMBRE_NACIONALIDAD", "NACIONALIDAD");
        CampoOpcional("Delito", "DELITO");
        CampoOpcional("Institucion", "INSTITUCION");
        CampoOpcional("InstitucionOficial", "INSTITUCION_1");
        var folioIndexado = columnas.Contains("RND_FOLIO_BUSQUEDA");
        var nombreIndexado = columnas.Contains("RND_NOMBRE_BUSQUEDA");
        if(folioIndexado) campos.Add("[RND_FOLIO_BUSQUEDA]");
        if(nombreIndexado) campos.Add("[RND_NOMBRE_BUSQUEDA]");
        if(folioIndexado || nombreIndexado)
        {
            await db.ExecuteAsync("""
                SET ANSI_NULLS ON;
                SET ANSI_PADDING ON;
                SET ANSI_WARNINGS ON;
                SET ARITHABORT ON;
                SET CONCAT_NULL_YIELDS_NULL ON;
                SET QUOTED_IDENTIFIER ON;
                SET NUMERIC_ROUNDABORT OFF;
                """, transaction: tx);
        }
        var buscarAvisoPorIndice = nombreIndexado && await db.ExecuteScalarAsync<bool>("""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(@tabla)
                    AND name='IX_RND_NombreFechaBusqueda' AND is_disabled=0 AND is_hypothetical=0
            ) THEN 1 ELSE 0 END AS bit);
            """, new { tabla = "dbo." + tabla }, tx);
        var fuenteSql = $"SELECT {string.Join(", ", campos)} FROM [dbo].[{tabla}]";
        var filtroAdministrativas = fa ? "1 = 1" : "r.FOLIO_DETENIDO NOT LIKE '%/IA/%' AND r.FOLIO_DETENIDO NOT LIKE '%/AI/%'";
        // #solicitud vive sólo en tempdb para esta conexión; no escribe tablas de RND.
        await db.ExecuteAsync("CREATE TABLE #solicitud(fila int PRIMARY KEY, folio nvarchar(40), nombre nvarchar(300), fecha date);", transaction: tx);
        using var solicitudes = new DataTable();
        solicitudes.Columns.Add("fila", typeof(int));
        solicitudes.Columns.Add("folio", typeof(string));
        solicitudes.Columns.Add("nombre", typeof(string));
        solicitudes.Columns.Add("fecha", typeof(DateTime));
        foreach(var registro in registros)
        {
            solicitudes.Rows.Add(registro.Fila, ExcelCargaService.Normalizar(registro.FolioRnd),
                ExcelCargaService.Normalizar(registro.NombreDetenido), registro.FechaDetencion.Date);
        }
        using(var copia = new SqlBulkCopy(db, SqlBulkCopyOptions.Default, tx))
        {
            copia.DestinationTableName = "#solicitud";
            foreach(DataColumn columna in solicitudes.Columns)
            {
                copia.ColumnMappings.Add(columna.ColumnName, columna.ColumnName);
            }
            await copia.WriteToServerAsync(solicitudes);
        }
        await db.ExecuteAsync("""
            CREATE INDEX IX_solicitud_folio ON #solicitud(folio);
            CREATE INDEX IX_solicitud_nombre ON #solicitud(fecha, nombre);
            """, transaction: tx);
        var nombrePrSql = "TRIM(CONCAT_WS(' ', NULLIF(TRIM(r.NOMBRE_PR), ''), NULLIF(TRIM(r.APELLIDO_PATERNO_PR), ''), NULLIF(TRIM(r.APELLIDO_MATERNO_PR), '')))";
        nombrePrSql = $"REPLACE(REPLACE(REPLACE({nombrePrSql}, CHAR(9), ' '), CHAR(10), ' '), CHAR(13), ' ')";
        for(var paso = 0; paso < 9; paso++)
        {
            nombrePrSql = $"REPLACE({nombrePrSql}, '  ', ' ')";
        }
        var folioBusqueda = folioIndexado ? "r.RND_FOLIO_BUSQUEDA" : "TRIM(r.FOLIO_DETENIDO)";
        var nombreBusqueda = nombreIndexado ? "r.RND_NOMBRE_BUSQUEDA" : nombrePrSql;
        var unionFolio = folioIndexado ? "INNER JOIN" : "INNER HASH JOIN";
        var unionNombre = nombreIndexado ? "INNER JOIN" : "INNER HASH JOIN";
        var fechaExacta = nombreIndexado
            ? "r.FECHA_DETENCION >= s.fecha AND r.FECHA_DETENCION < DATEADD(day, 1, s.fecha)"
            : "TRY_CONVERT(date, r.FECHA_DETENCION) = s.fecha";
        logger.LogInformation("Cruce {Tabla}: claves preparadas en tabla diaria, folio={FolioIndexado}, nombre={NombreIndexado}",
            tabla, folioIndexado, nombreIndexado);
        // La fuente procede de metadatos y nombres estrictos. Sólo se crean objetos locales en tempdb.
        var proyeccion = """
            SELECT DISTINCT s.fila, CONVERT(nvarchar(40), r.FOLIO_DETENIDO) AS Folio,
                CONVERT(nvarchar(80), r.ID_DETENIDO) AS IdDetenido,
                CONVERT(nvarchar(80), r.ID_DETENCION) AS IdDetencion,
                CONVERT(nvarchar(80), r.ID_PUESTA_DISPOSICION) AS IdPuesta,
                CONCAT_WS(' ', NULLIF(TRIM(r.NOMBRE_PR), ''), NULLIF(TRIM(r.APELLIDO_PATERNO_PR), ''), NULLIF(TRIM(r.APELLIDO_MATERNO_PR), '')) AS NombrePr,
                CONCAT_WS(' ', NULLIF(TRIM(r.NOMBRE_MP), ''), NULLIF(TRIM(r.APELLIDO_PATERNO_MP), ''), NULLIF(TRIM(r.APELLIDO_MATERNO_MP), '')) AS NombreMp,
                TRY_CONVERT(datetime2, r.FECHA_DETENCION) AS FechaDetencion,
                COALESCE(r.ENTIDAD_DETENCION, '') AS Entidad,
                COALESCE(r.NOMBRE_FISCALIA, '') AS Fiscalia, COALESCE(r.NOMBRE_FUERO, '') AS Fuero,
                r.Municipio, r.Autoridad, r.Motivo, r.Tipo, r.Edad,
                r.FechaNacimiento,
                r.Sexo, r.Nacionalidad, r.Delito, r.Institucion, r.InstitucionOficial, CAST(@porFolio AS bit) AS PorFolio
            """;
        var preparacionMs = reloj.ElapsedMilliseconds;
        logger.LogInformation("Cruce {Tabla}: preparación {Ms} ms; iniciando búsqueda por folio", tabla, preparacionMs);
        // El hash join evita recorrer la tabla diaria una vez por cada fila del Excel.
        List<FilaRnd> candidatos = registros.Any(r => !string.IsNullOrWhiteSpace(r.FolioRnd))
            ? (await db.QueryAsync<FilaRnd>($"""
            {proyeccion}
            INTO #coincidencia
            FROM ({fuenteSql}) r
            {unionFolio} #solicitud s ON s.folio <> ''
                AND {folioBusqueda} = s.folio COLLATE Latin1_General_100_CI_AI
            WHERE {filtroAdministrativas}
            OPTION(RECOMPILE);
            DELETE s FROM #solicitud s WHERE EXISTS(SELECT 1 FROM #coincidencia c WHERE c.fila = s.fila);
            SELECT * FROM #coincidencia;
            DROP TABLE #coincidencia;
            """, new { porFolio = true }, tx, commandTimeout: 180)).ToList() : [];
        var folioMs = reloj.ElapsedMilliseconds;
        var pendientes = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM #solicitud WHERE nombre <> ''", transaction: tx);
        logger.LogInformation("Cruce {Tabla}: folios {Ms} ms; filas encontradas {Encontradas}; pendientes con nombre {Pendientes}",
            tabla, folioMs - preparacionMs, candidatos.Select(c => c.Fila).Distinct().Count(), pendientes);
        if(pendientes > 0)
        {
            // Acotar por fechas originales, sin transformar la columna fuente en el filtro de rango.
            // Las fechas anteriores a la quincena siguen siendo válidas.
            var rango = await db.QuerySingleAsync<RangoFechas>("""
                SELECT MIN(fecha) AS Desde, DATEADD(day, 1, MAX(fecha)) AS Hasta
                FROM #solicitud WHERE nombre <> '';
                """, transaction: tx);
            var porNombre = await db.QueryAsync<FilaRnd>($"""
                {proyeccion}
                INTO #coincidenciaNombre
                FROM ({fuenteSql}) r
                {unionNombre} #solicitud s ON s.nombre <> ''
                    AND {fechaExacta}
                    AND {nombreBusqueda} = s.nombre COLLATE Latin1_General_100_CI_AI
                WHERE {filtroAdministrativas}
                    AND r.FECHA_DETENCION >= @Desde AND r.FECHA_DETENCION < @Hasta
                OPTION(RECOMPILE);
                DELETE s FROM #solicitud s WHERE EXISTS(SELECT 1 FROM #coincidenciaNombre c WHERE c.fila = s.fila);
                SELECT * FROM #coincidenciaNombre;
                DROP TABLE #coincidenciaNombre;
                """, new { porFolio = false, rango.Desde, rango.Hasta }, tx, commandTimeout: 180);
            candidatos.AddRange(porNombre);
        }
        HashSet<int> nombresConOtraFecha = [];
        if(pendientes > candidatos.Where(c => !c.PorFolio).Select(c => c.Fila).Distinct().Count())
        {
            var relojAvisos = Stopwatch.StartNew();
            if(!fa)
            {
                var nombres = await db.QueryAsync<FilaRnd>($"""
                    {proyeccion}
                    FROM ({fuenteSql}) r
                    {unionNombre} #solicitud s ON s.nombre <> ''
                        AND {nombreBusqueda} = s.nombre COLLATE Latin1_General_100_CI_AI
                    WHERE {filtroAdministrativas}
                    OPTION(RECOMPILE);
                    """, new { porFolio = false }, tx, commandTimeout: 180);
                candidatos.AddRange(nombres);
                nombresConOtraFecha = nombres.Select(n => n.Fila).ToHashSet();
            }
            else
            {
                // Una advertencia solo necesita la primera coincidencia. La tabla diaria
                // indexada se consulta directamente para evitar un join masivo y DISTINCT.
                var sqlAvisos = buscarAvisoPorIndice ? $"""
                    SELECT s.fila FROM #solicitud s
                    WHERE s.nombre <> '' AND EXISTS (
                        SELECT 1
                        FROM [dbo].[{tabla}] r WITH (FORCESEEK (IX_RND_NombreFechaBusqueda (RND_NOMBRE_BUSQUEDA)))
                        WHERE r.RND_NOMBRE_BUSQUEDA = s.nombre COLLATE Latin1_General_100_CI_AI
                            AND {filtroAdministrativas}
                            AND TRY_CONVERT(date, r.FECHA_DETENCION) <> s.fecha
                    )
                    OPTION(RECOMPILE);
                    """ : $"""
                    SELECT DISTINCT s.fila
                    FROM ({fuenteSql}) r
                    INNER HASH JOIN #solicitud s ON s.nombre <> ''
                        AND {nombreBusqueda} = s.nombre COLLATE Latin1_General_100_CI_AI
                    WHERE {filtroAdministrativas}
                        AND TRY_CONVERT(date, r.FECHA_DETENCION) <> s.fecha
                    OPTION(RECOMPILE);
                    """;
                var soloNombre = await db.QueryAsync<int>(sqlAvisos, transaction: tx, commandTimeout: 180);
                logger.LogInformation("Cruce {Tabla}: avisos por nombre {Ms} ms; búsqueda indexada={Indexada}",
                    tabla, relojAvisos.ElapsedMilliseconds, buscarAvisoPorIndice);
                nombresConOtraFecha = soloNombre.ToHashSet();
            }
        }
        logger.LogInformation("Cruce {Tabla}: nombres {Ms} ms; total {TotalMs} ms", tabla, reloj.ElapsedMilliseconds - folioMs, reloj.ElapsedMilliseconds);
        await db.ExecuteAsync("DROP TABLE #solicitud;", transaction: tx);
        var filas = candidatos.GroupBy(c => c.Fila).ToDictionary(g => g.Key,
            g => g.GroupBy(c => new CoincidenciaRnd(c.Folio, c.IdDetenido, c.IdDetencion, c.IdPuesta,
                c.NombrePr, c.NombreMp, c.FechaDetencion, c.Entidad, c.Fiscalia, c.Fuero,
                c.PorFolio ? "Folio" : "Nombre PR", c.Municipio, c.Autoridad, c.Motivo, c.Tipo))
                .Select(grupo =>
                {
                    var detalle = grupo.First();
                    var delitos = grupo.Select(c => c.Delito?.Trim()).OfType<string>()
                        .Where(v => v.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray();
                    var instituciones = grupo.SelectMany(c => new[] { c.Institucion, c.InstitucionOficial })
                        .OfType<string>().Where(v => !string.IsNullOrWhiteSpace(v))
                        .Distinct().Order(StringComparer.Ordinal).ToArray();
                    return grupo.Key with
                    {
                        Edad = detalle.Edad, FechaNacimiento = detalle.FechaNacimiento, Sexo = detalle.Sexo,
                        Nacionalidad = detalle.Nacionalidad, Delito = delitos.Length == 0 ? null : string.Join("; ", delitos),
                        Instituciones = instituciones
                    };
                }).ToList());
        await tx.CommitAsync();
        logger.LogInformation("Cruce RND con {Tabla}: filas {Filas}; por folio {PorFolio}; por nombre PR {PorNombre}; sin coincidencia {SinCoincidencia}",
            tabla, registros.Count, filas.Count(f => f.Value.Any(c => c.Metodo == "Folio")),
            filas.Count(f => f.Value.Any(c => c.Metodo == "Nombre PR")), registros.Count - filas.Count);
        return new ResultadoCruceRnd(tabla, DateTime.ParseExact(tabla.Substring(12, 8), "yyyyMMdd", CultureInfo.InvariantCulture), filas)
        { NombresConOtraFecha = nombresConOtraFecha };
    }

    public static IncidenciaValidacion Detallar(RegistroCarga registro, ResultadoCruceRnd resultado)
    {
        var normal = resultado.Filas.GetValueOrDefault(registro.Fila) ?? [];
        var fa = resultado.Administrativas.GetValueOrDefault(registro.Fila) ?? [];
        var coincidencias = normal.Count > 0 ? normal : fa;
        var estado = normal.Count > 0 ? "Localizado en RND normal" : fa.Count > 0 ? "Localizado en FA (no admisible)" : "No localizado";
        var fuente = normal.Count > 0 ? resultado.Tabla : resultado.TablaFa;
        var detalle = coincidencias.Count == 0
            ? $"Sin coincidencia admisible por folio o nombre PR. Normal: {resultado.Tabla}. FA: {resultado.TablaFa ?? "no consultada"}."
            : $"Fuente: {fuente}. Coincidencias: {coincidencias.Count}.\n" + string.Join("\n", coincidencias.Select(c =>
                $"Método: {c.Metodo}. Folio encontrado: {c.Folio}. Nombre PR: {c.NombrePr}. Nombre MP: {c.NombreMp}. " +
                $"Fecha: {c.FechaDetencion:dd/MM/yyyy}. Entidad: {c.Entidad}. Fiscalía: {c.Fiscalia}. " +
                $"ID detenido: {c.IdDetenido}. ID detención: {c.IdDetencion}. ID puesta: {c.IdPuesta}."));
        if(resultado.NombresConOtraFecha.Contains(registro.Fila))
            detalle += normal.Count > 0
                ? "\nLocalizado por nombre. La fecha de RND difiere de la informada o no está disponible."
                : "\nEl nombre coincide en RND_FA con otra fecha de detención.";
        if(normal.Count > 0) detalle += "\nFA no consultada para esta fila: ya se localizó en la serie normal.";
        if(fa.Count > 0) detalle += $"\nSin coincidencia en normal: {resultado.Tabla}.";
        return new IncidenciaValidacion("Cruce", registro.Fila, "RND", estado,
            $"Folio: {registro.FolioRnd}; nombre: {registro.NombreDetenido}; fecha: {registro.FechaDetencion:dd/MM/yyyy}", detalle);
    }

    private sealed class RangoFechas
    {
        public DateTime Desde { get; set; }
        public DateTime Hasta { get; set; }
    }

    private sealed class FilaRnd
    {
        public int Fila { get; set; }
        public string? Municipio { get; set; }
        public string? Autoridad { get; set; }
        public string? Motivo { get; set; }
        public string? Tipo { get; set; }
        public string? Edad { get; set; }
        public DateTime? FechaNacimiento { get; set; }
        public string? Sexo { get; set; }
        public string? Nacionalidad { get; set; }
        public string? Delito { get; set; }
        public string? Institucion { get; set; }
        public string? InstitucionOficial { get; set; }
        public bool PorFolio { get; set; }
        public string Folio { get; set; } = "";
        public string IdDetenido { get; set; } = "";
        public string IdDetencion { get; set; } = "";
        public string? IdPuesta { get; set; }
        public string NombrePr { get; set; } = "";
        public string NombreMp { get; set; } = "";
        public DateTime? FechaDetencion { get; set; }
        public string Entidad { get; set; } = "";
        public string Fiscalia { get; set; } = "";
        public string Fuero { get; set; } = "";
    }
}
