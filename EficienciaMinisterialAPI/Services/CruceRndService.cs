using System.Globalization;
using System.Data;
using System.Diagnostics;
using Dapper;
using EficienciaMinisterialAPI.Data;
using Microsoft.Data.SqlClient;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public sealed class CruceRndService(IConfiguration configuration, SqlConnectionFactory factory, ILogger<CruceRndService> logger)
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

    internal sealed record Lote(DateTime Inicio, DateTime Fin, IReadOnlyList<RegistroCarga> Registros);

    // Se comparte la lectura de candidatos. Cada grupo resuelve sus propios empates y reservas.
    private sealed class Grupo(IReadOnlyList<SolicitudRnd> solicitudes, CriteriosCruceRnd reglas)
    {
        public IReadOnlyList<SolicitudRnd> Solicitudes { get; } = solicitudes;
        public AsignacionRnd Asignacion { get; } = new(solicitudes, reglas);
        public Dictionary<int,List<CoincidenciaRnd>> Filas { get; } = [];
        public HashSet<int> FueraDePeriodo { get; } = [];
        public Grupo? Faltas { get; set; }

        public ResultadoCruceRnd Resultado(string tabla, string? tablaFa)
        {
            var resultado = new ResultadoCruceRnd(tabla, DateTime.ParseExact(tabla.Substring(12,8), "yyyyMMdd", CultureInfo.InvariantCulture), Filas)
            {
                Revisiones = Asignacion.Revisiones,
                NombresConOtraFecha = Asignacion.Localizados.Where(e => e.Value.OtraFecha && Filas.ContainsKey(e.Key)).Select(e => e.Key).ToHashSet(),
                FoliosFueraDePeriodo = FueraDePeriodo
            };
            if(Faltas == null) return resultado;
            foreach(var (fila, motivo) in Faltas.Asignacion.Revisiones) resultado.Revisiones[fila] = motivo;
            resultado.NombresConOtraFecha.UnionWith(Faltas.Asignacion.AvisosFa);
            return resultado with { TablaFa = tablaFa, Administrativas = Faltas.Filas };
        }
    }

    public async Task<ResultadoCruceRnd> CruzarAsync(IReadOnlyList<RegistroCarga> registros, DateTime inicio, DateTime fin, Guid? entrega = null, bool historico = false)
        => (await CruzarLotesAsync([new(inicio, fin, registros)], entrega, historico, null, default)).Single();

    internal async Task<ResultadoCruceRnd[]> CruzarLotesAsync(IReadOnlyList<Lote> lotes, Guid? entrega, bool historico,
        Action<string>? avance, CancellationToken cancelacion)
    {
        if(lotes.Count == 0) return [];
        cancelacion.ThrowIfCancellationRequested();
        var inicio = lotes.Min(l => l.Inicio);
        var fin = lotes.Max(l => l.Fin);
        await using var operativa = await factory.AbrirAsync();
        using var datos = await operativa.QueryMultipleAsync("""
            SELECT desde_rnd DesdeRnd, inicio_historico InicioHistorico, dias_anticipacion DiasAnticipacion, dias_detencion DiasDetencion,
                letras_minimas LetrasMinimas, distancia_nombre DistanciaNombre, distancia_fonetica DistanciaFonetica,
                porcentaje_distancia PorcentajeDistancia, porcentaje_palabras PorcentajePalabras,
                distancia_palabra DistanciaPalabra, distancia_contenido DistanciaContenido
            FROM catalogo.criterios_cruce_rnd WHERE id=1;
            SELECT valor FROM catalogo.sin_dato_rnd;
            SELECT entidad, capturada, correcta FROM catalogo.correccion_entidad_folio_rnd;
            SELECT nombre, id FROM catalogo.entidad WHERE permite_captura=1
            UNION SELECT a.valor,e.id FROM catalogo.entidad_alias a JOIN catalogo.entidad e ON e.id=a.id_entidad WHERE e.permite_captura=1;
            SELECT DISTINCT c.periodo_inicio,c.periodo_fin,m.folio,r.nombre_detenido,r.fecha_detencion,r.entidad
            FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON r.id_carga=c.id
            JOIN primer_respondiente.coincidencia_rnd m ON m.registro=r.id
            WHERE c.vigente=1 AND c.reabierta=0 AND c.estado='CONFIRMADA' AND r.estado_cruce='LOCALIZADO'
              AND c.periodo_inicio>=@inicio AND c.periodo_fin<=@fin AND (@historico=1 OR c.id=@entrega OR c.institucion<>@corporacion);
            """, new
            {
                inicio = inicio == default ? (DateTime?)null : inicio,
                fin = fin == default ? (DateTime?)null : fin,
                entrega, historico, corporacion = lotes[0].Registros.FirstOrDefault()?.Corporacion
            });
        var reglas = await datos.ReadSingleAsync<CriteriosCruceRnd>();
        var sinDato = (await datos.ReadAsync<string>()).Select(ReglasCruceRnd.Nombre).ToHashSet();
        var correcciones = (await datos.ReadAsync<(byte Entidad, string Capturada, string Correcta)>())
            .GroupBy(a => a.Entidad).ToDictionary(g => g.Key, g => g.ToDictionary(a => a.Capturada.Trim(), a => a.Correcta.Trim()));
        var entidades = (await datos.ReadAsync<(string Valor, byte Entidad)>()).ToList();
        var reservados = (await datos.ReadAsync<(DateTime Inicio, DateTime Fin, string Folio, string Nombre, DateTime Fecha, byte Entidad)>())
            .ToLookup(r => (r.Inicio, r.Fin));
        var grupos = new List<Grupo>(lotes.Count);
        foreach(var lote in lotes)
        {
            var solicitudes = new List<SolicitudRnd>(lote.Registros.Count);
            var grupo = new Grupo(solicitudes, reglas);
            foreach(var r in lote.Registros)
            {
                var original = ExcelCargaService.Normalizar(r.FolioRnd);
                if(sinDato.Contains(ReglasCruceRnd.Nombre(original))) original = "";
                var soloFolio = historico && lote.Inicio == default;
                bool fuera = false;
                var corregido = (historico && r.Entidad == 0) || lote.Inicio == default ? "" : ReglasCruceRnd.CorregirFolio(original, r.FechaDetencion, lote.Inicio, lote.Fin,
                    correcciones.GetValueOrDefault(r.Entidad), out fuera);
                if(fuera) grupo.FueraDePeriodo.Add(r.Fila);
                var nombre = ReglasCruceRnd.Nombre(r.NombreDetenido);
                if(nombre.Count(char.IsAsciiLetter) < reglas.LetrasMinimas || sinDato.Contains(nombre)) nombre = "";
                solicitudes.Add(new(r, original, corregido, nombre, soloFolio ? default : reglas.DesdeNombre(historico ? reglas.InicioHistorico : lote.Inicio, r.FechaDetencion), soloFolio));
            }
            foreach(var r in reservados[(lote.Inicio, lote.Fin)])
                grupo.Asignacion.Reservar(r.Folio, ReglasCruceRnd.Nombre(r.Nombre), r.Fecha, r.Entidad);
            grupos.Add(grupo);
        }
        var tabla = await CruzarSerieAsync(grupos, false, reglas, entidades, sinDato, avance, cancelacion);
        var faltas = new List<Grupo>();
        foreach(var grupo in grupos)
        {
            var pendientes = grupo.Solicitudes.Where(s => !grupo.Asignacion.Localizados.ContainsKey(s.Registro.Fila)
                && !grupo.Asignacion.Revisiones.ContainsKey(s.Registro.Fila)).ToList();
            if(pendientes.Count == 0) continue;
            grupo.Faltas = new Grupo(pendientes, reglas);
            faltas.Add(grupo.Faltas);
        }
        var tablaFa = faltas.Count == 0 ? null : await CruzarSerieAsync(faltas, true, reglas, entidades, sinDato, avance, cancelacion);
        return grupos.Select(g => g.Resultado(tabla, tablaFa)).ToArray();
    }

    private async Task<string> CruzarSerieAsync(IReadOnlyList<Grupo> grupos, bool fa, CriteriosCruceRnd reglas,
        List<(string Valor, byte Entidad)> entidades, HashSet<string> sinDato, Action<string>? avance, CancellationToken cancelacion)
    {
        var serie = fa ? "RND_FA" : "RND";
        var reloj = Stopwatch.StartNew();
        void Etapa(string operacion)
        {
            cancelacion.ThrowIfCancellationRequested();
            avance?.Invoke($"{serie} · {operacion}");
            logger.LogInformation("Cruce {Serie} · {Etapa} · {Ms} ms acumulados", serie, operacion, reloj.ElapsedMilliseconds);
        }
        var registros = grupos.SelectMany(g => g.Solicitudes).ToList();
        var desdeRnd = reglas.DesdeRnd;
        logger.LogInformation("Inicio cruce {Serie}: {Filas} filas en {Grupos} grupos", serie, registros.Count, grupos.Count);
        Etapa("Buscando folios");
        await using var db = AbrirFuente();
        await db.OpenAsync(cancelacion);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(cancelacion);
        var (tabla,columnas) = await FuenteAsync(db,tx,fa);
        logger.LogInformation("Conexión y bloqueo {Serie}: {Ms} ms", serie, reloj.ElapsedMilliseconds);
        string[] requeridas = ["FOLIO_DETENIDO", "ID_DETENIDO", "ID_DETENCION", "ID_PUESTA_DISPOSICION", "NOMBRE_PR", "APELLIDO_PATERNO_PR", "APELLIDO_MATERNO_PR", "NOMBRE_MP", "APELLIDO_PATERNO_MP", "APELLIDO_MATERNO_MP", "FECHA_DETENCION", "ENTIDAD_DETENCION", "NOMBRE_FISCALIA", "NOMBRE_FUERO", "FECHA_INSERTA"];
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
        var fuente = $"(SELECT {string.Join(", ", campos)} FROM [dbo].[{tabla}])";
        var folioSql = folioIndexado ? "r.RND_FOLIO_BUSQUEDA" : "TRIM(r.FOLIO_DETENIDO)";
        var nombrePr = "CONCAT_WS(' ', NULLIF(TRIM(r.NOMBRE_PR), ''), NULLIF(TRIM(r.APELLIDO_PATERNO_PR), ''), NULLIF(TRIM(r.APELLIDO_MATERNO_PR), ''))";
        var nombreSql = nombreIndexado ? "r.RND_NOMBRE_BUSQUEDA" : nombrePr;
        var admitido = fa ? "1=1" : "r.FOLIO_DETENIDO NOT LIKE '%/IA/%' AND r.FOLIO_DETENIDO NOT LIKE '%/AI/%'";
        const string colacion = "Latin1_General_100_CI_AI";
        // La clave temporal debe distinguir las variantes que .NET conserva.
        // Los JOIN con RND siguen usando la intercalación de búsqueda.
        await db.ExecuteAsync($"""
            CREATE TABLE #folios (folio nvarchar(40) COLLATE Latin1_General_100_BIN2 PRIMARY KEY);
            CREATE TABLE #nombres (nombre nvarchar(300) COLLATE {colacion} NOT NULL);
            CREATE INDEX IX_nombres ON #nombres(nombre);
            CREATE TABLE #entidades (valor nvarchar(240) COLLATE {colacion} NOT NULL, entidad tinyint NOT NULL);
            CREATE TABLE #bloques (entidad tinyint NOT NULL, mes date NOT NULL, desde date NOT NULL, PRIMARY KEY(entidad,mes));
            """, transaction: tx);

        await CopiarClavesAsync(db, tx, "#folios", "folio", registros.SelectMany(s => new[] { s.Original, s.Corregido }));
        var encontrados = await db.QueryAsync<string>(new CommandDefinition($"""
            SELECT DISTINCT k.folio FROM #folios k JOIN {fuente} r ON {folioSql}=k.folio COLLATE {colacion}
            WHERE r.FECHA_INSERTA>=@desdeRnd AND {admitido} OPTION(RECOMPILE);
            """, new { desdeRnd }, tx, commandTimeout: 180, cancellationToken: cancelacion));
        var folios = encontrados.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach(var grupo in grupos) grupo.Asignacion.PorFolio(folios);

        using var alias = new DataTable();
        alias.Columns.Add("valor", typeof(string));
        alias.Columns.Add("entidad", typeof(byte));
        foreach(var (valor, entidad) in entidades) alias.Rows.Add(valor, entidad);
        await DatosRelacionales.CopiarAsync(db, tx, alias, "#entidades");
        const string unirEntidad = "JOIN #entidades e ON e.valor = TRIM(r.ENTIDAD_DETENCION) COLLATE " + colacion;
        var pendientes = grupos.SelectMany(g => g.Asignacion.Pendientes).ToList();
        if(pendientes.Count > 0)
        {
            Etapa("Comparando nombres");
            await CopiarClavesAsync(db, tx, "#nombres", "nombre", pendientes.Select(s => s.Nombre));
            var desde = pendientes.Min(s => s.DesdeNombre);
            // La rama de símbolos permite aplicar la misma limpieza C# a nombres históricamente capturados con puntuación.
            var exactos = await db.QueryAsync<CandidatoRnd>(new CommandDefinition($"""
                SELECT DISTINCT {folioSql} Folio, {nombrePr} Nombre, CONVERT(date,r.FECHA_DETENCION) Fecha,
                    ISNULL(e.entidad, 0) Entidad, CONVERT(date,r.FECHA_INSERTA) Insercion
                FROM {fuente} r JOIN #nombres n ON {nombreSql}=n.nombre COLLATE {colacion}
                LEFT {unirEntidad}
                WHERE r.FECHA_INSERTA>=@desde AND LEN({folioSql}) BETWEEN 1 AND 40 AND {admitido}
                UNION
                SELECT {folioSql}, {nombrePr}, CONVERT(date,r.FECHA_DETENCION), ISNULL(e.entidad, 0), CONVERT(date,r.FECHA_INSERTA)
                FROM {fuente} r LEFT {unirEntidad}
                WHERE r.FECHA_INSERTA>=@desde AND LEN({folioSql}) BETWEEN 1 AND 40 AND {admitido}
                    AND ({nombreSql} COLLATE {colacion} LIKE N'%[^A-Z0-9 ]%' OR {nombreSql} LIKE N'%  %' OR {nombreSql} IS NULL)
                OPTION(RECOMPILE);
                """, new { desde }, tx, commandTimeout: 180, cancellationToken: cancelacion));
            AsignacionRnd.PorNombreExacto(grupos.Select(g => g.Asignacion),
                exactos.Select(c => c with { Nombre = ReglasCruceRnd.Nombre(c.Nombre) }), fa);
        }
        if(!fa && grupos.Any(g => g.Asignacion.Pendientes.Any()))
        {
            Etapa("Revisando similitud y fonética");
            using var bloques = new DataTable();
            bloques.Columns.Add("entidad", typeof(byte));
            bloques.Columns.Add("mes", typeof(DateTime));
            bloques.Columns.Add("desde", typeof(DateTime));
            foreach(var grupo in grupos.SelectMany(g => g.Asignacion.Pendientes).GroupBy(s =>
                (s.Registro.Entidad, Mes: new DateTime(s.Registro.FechaDetencion.Year, s.Registro.FechaDetencion.Month, 1))))
                bloques.Rows.Add(grupo.Key.Entidad, grupo.Key.Mes, grupo.Min(s => s.DesdeNombre));
            await DatosRelacionales.CopiarAsync(db, tx, bloques, "#bloques");
            var candidatos = await db.QueryAsync<CandidatoRnd>(new CommandDefinition($"""
                SELECT DISTINCT {folioSql} Folio,{nombrePr} Nombre,CONVERT(date,r.FECHA_DETENCION) Fecha,e.entidad Entidad,CONVERT(date,r.FECHA_INSERTA) Insercion
                FROM {fuente} r {unirEntidad}
                JOIN #bloques b ON b.entidad=e.entidad AND r.FECHA_DETENCION>=b.mes AND CONVERT(date,r.FECHA_DETENCION)<=EOMONTH(b.mes)
                WHERE r.FECHA_INSERTA>=b.desde AND LEN({folioSql}) BETWEEN 1 AND 40 AND {admitido} OPTION(RECOMPILE);
                """, transaction: tx, commandTimeout: 180, cancellationToken: cancelacion));
            AsignacionRnd.PorSimilitud(grupos.Select(g => g.Asignacion),
                candidatos.Select(c => c with { Nombre = ReglasCruceRnd.Nombre(c.Nombre) })
                    .Where(c => c.Nombre.Count(char.IsAsciiLetter) >= reglas.LetrasMinimas && !sinDato.Contains(c.Nombre))
                    .Distinct(), cancelacion);
        }

        if(grupos.Any(g => g.Asignacion.Localizados.Count > 0))
        {
            Etapa("Recuperando coincidencias");
            await db.ExecuteAsync("TRUNCATE TABLE #folios", transaction: tx);
            await CopiarClavesAsync(db, tx, "#folios", "folio", grupos.SelectMany(g => g.Asignacion.Localizados.Values).Select(v => v.Folio));
            var detalles = await db.QueryAsync<FilaRnd>(new CommandDefinition($"""
                SELECT k.folio Folio, CONVERT(nvarchar(80),r.ID_DETENIDO) IdDetenido, CONVERT(nvarchar(80),r.ID_DETENCION) IdDetencion,
                    CONVERT(nvarchar(80),r.ID_PUESTA_DISPOSICION) IdPuesta, {nombrePr} NombrePr,
                    CONCAT_WS(' ', NULLIF(TRIM(r.NOMBRE_MP),''),NULLIF(TRIM(r.APELLIDO_PATERNO_MP),''),NULLIF(TRIM(r.APELLIDO_MATERNO_MP),'')) NombreMp,
                    TRY_CONVERT(datetime2,r.FECHA_DETENCION) FechaDetencion,r.ENTIDAD_DETENCION Entidad,r.NOMBRE_FISCALIA Fiscalia,
                    r.NOMBRE_FUERO Fuero,r.Municipio,r.Autoridad,r.Motivo,r.Tipo,r.Edad,r.FechaNacimiento,r.Sexo,
                    r.Nacionalidad,r.Delito,r.Institucion,r.InstitucionOficial, e.entidad IdEntidad
                FROM #folios k JOIN {fuente} r ON {folioSql}=k.folio COLLATE {colacion}
                LEFT {unirEntidad}
                WHERE r.FECHA_INSERTA>=@desdeRnd AND {admitido} OPTION(RECOMPILE);
                """, new { desdeRnd }, tx, commandTimeout: 180, cancellationToken: cancelacion));
            var porFolio = detalles.GroupBy(r => (r.Folio, r.IdDetenido, r.IdDetencion, r.IdEntidad))
                .Select(g => (g.Key.IdEntidad, Persona: Agrupar(g)))
                .ToLookup(c => c.Persona.Folio, StringComparer.OrdinalIgnoreCase);
            foreach(var grupo in grupos)
            {
                var asignacion = grupo.Asignacion;
                foreach(var s in grupo.Solicitudes)
                {
                    var fila = s.Registro.Fila;
                    if(!asignacion.Localizados.TryGetValue(fila, out var enlace)) continue;
                    var porFolioInformado = enlace.Metodo is ReglasCruceRnd.Folio or ReglasCruceRnd.FolioCorregido;
                    var personas = porFolio[enlace.Folio]
                        .Where(c => porFolioInformado || c.IdEntidad == s.Registro.Entidad || (!fa && enlace.Metodo == ReglasCruceRnd.Exacto))
                        .Select(c => c.Persona).ToList();
                    if(personas.Count > 1)
                    {
                        personas = personas.Where(c => s.Nombre.Length > 0 && ReglasCruceRnd.Nombre(c.NombrePr) == s.Nombre).ToList();
                        if(personas.Count > 1)
                            personas = personas.Where(c => c.FechaDetencion?.Date == s.Registro.FechaDetencion.Date).ToList();
                    }
                    if(personas.Count != 1)
                    {
                        asignacion.Revisiones[fila] = "Por revisar. El folio no identifica una única detención en RND. Verifica el nombre y la fecha.";
                        continue;
                    }
                    grupo.Filas.Add(fila, [personas[0] with { Metodo = enlace.Metodo }]);
                }
            }
        }
        await tx.CommitAsync();
        logger.LogInformation("Cruce {Tabla}: {Filas} filas, {Localizadas} localizadas, {Revisar} por revisar en {Ms} ms",
            tabla, registros.Count, grupos.Sum(g => g.Filas.Count),
            grupos.Sum(g => g.Asignacion.Revisiones.Count), reloj.ElapsedMilliseconds);
        return tabla;
    }

    private SqlConnection AbrirFuente()
    {
        var cadena = configuration.GetConnectionString("RndDestino");
        if(string.IsNullOrWhiteSpace(cadena))
        {
            throw new InvalidOperationException("Configure ConnectionStrings__RndDestino para consultar las cargas diarias de RND.");
        }
        if(!new SqlConnectionStringBuilder(cadena).InitialCatalog.Equals("RND", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("RndDestino debe apuntar a la base RND del destino DBBridge.");
        }
        return new SqlConnection(cadena);
    }

    private static async Task<(string Tabla, HashSet<string> Columnas)> FuenteAsync(SqlConnection db, SqlTransaction tx, bool fa)
    {
        // Mismo recurso y base de DBBridge: una carga no se consulta antes de su commit.
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=@recurso, @LockMode='Shared',
                @LockOwner='Transaction', @LockTimeout=30000;
            SELECT @r;
            """, new { recurso = fa ? "DBBridge_RND_FA" : "DBBridge_RND" }, transaction: tx, commandTimeout: 40);
        if(bloqueo < 0) throw new InvalidOperationException("La carga diaria de RND está en proceso. Intente nuevamente.");
        var tablas = await db.QueryAsync<string>("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo') AND name LIKE 'tablero[_]rnd[_]%'", transaction: tx);
        var hoy = TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, "America/Mexico_City").Date;
        var tabla = UltimaTabla(tablas, hoy, fa) ?? throw new InvalidOperationException("No existe una carga diaria válida para la serie RND solicitada en el destino.");
        var columnas = (await db.QueryAsync<string>("SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@objeto)", new { objeto = "dbo." + tabla }, tx)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (tabla,columnas);
    }

    // Solo se agregan destinos. Nunca se reemplaza el cruce que respalda una entrega.
    internal async Task<(int Estatales,int Federales,int EnRevision)> ActualizarDestinosAsync(int usuario, CancellationToken token)
    {
        await using var em=await factory.AbrirAsync();
        var claves=await em.QueryAsync<string>("SELECT DISTINCT folio FROM fiscalia.origen",commandTimeout:120);
        using var autoridades=new DataTable();
        foreach(var campo in new[]{"folio","persona","detencion","autoridad"}) autoridades.Columns.Add(campo,typeof(string));
        await using(var db=AbrirFuente())
        {
            await db.OpenAsync(token);
            await using var consulta=(SqlTransaction)await db.BeginTransactionAsync(token);
            var (tabla,columnas)=await FuenteAsync(db,consulta,false);
            var folio=columnas.Contains("RND_FOLIO_BUSQUEDA")?"r.RND_FOLIO_BUSQUEDA":"TRIM(r.FOLIO_DETENIDO)";
            await db.ExecuteAsync("SET ARITHABORT ON; CREATE TABLE #folios(folio nvarchar(40) COLLATE Latin1_General_100_BIN2 PRIMARY KEY);",transaction:consulta);
            await CopiarClavesAsync(db,consulta,"#folios","folio",claves);
            var fuente=await db.QueryAsync<(string Folio,string Persona,string Detencion,string Autoridad)>(new CommandDefinition($"""
                WITH ultimas AS (
                    SELECT f.folio,CONVERT(nvarchar(80),r.ID_DETENIDO) persona,CONVERT(nvarchar(80),r.ID_DETENCION) detencion,
                        TRIM(COALESCE(r.NOMBRE_FISCALIA,N'')) autoridad,
                        DENSE_RANK() OVER(PARTITION BY f.folio,r.ID_DETENIDO,r.ID_DETENCION ORDER BY TRY_CONVERT(datetime2,r.FECHA_INSERTA) DESC) posicion
                    FROM #folios f JOIN dbo.[{tabla}] r ON {folio}=f.folio COLLATE Latin1_General_100_CI_AI
                    WHERE r.ID_DETENIDO IS NOT NULL AND r.ID_DETENCION IS NOT NULL
                )
                SELECT DISTINCT folio,persona,detencion,autoridad FROM ultimas WHERE posicion=1;
                """,transaction:consulta,commandTimeout:180,cancellationToken:token));
            foreach(var f in fuente) autoridades.Rows.Add(f.Folio,f.Persona,f.Detencion,f.Autoridad);
            await consulta.CommitAsync(token);
        }
        await using var tx=(SqlTransaction)await em.BeginTransactionAsync(token);
        await em.ExecuteAsync("""
            CREATE TABLE #autoridades(folio nvarchar(40) COLLATE database_default,persona nvarchar(80) COLLATE database_default,
                detencion nvarchar(80) COLLATE database_default,autoridad nvarchar(max) COLLATE Latin1_General_100_CI_AI);
            """,transaction:tx);
        await DatosRelacionales.CopiarAsync(em,tx,autoridades,"#autoridades");
        var cambios=await em.QuerySingleAsync<(int,int,int)>(new CommandDefinition("""
            SELECT o.folio,o.id_detenido,o.id_detencion,
                CASE WHEN COUNT(*)=COUNT(a.tipo) AND MIN(a.tipo)=MAX(a.tipo) THEN MIN(a.tipo) END tipo
            INTO #cambios
            FROM fiscalia.origen o JOIN #autoridades x ON x.folio=o.folio AND x.persona=o.id_detenido AND x.detencion=o.id_detencion
            LEFT JOIN catalogo.autoridad_fiscalia a ON a.nombre=x.autoridad
            GROUP BY o.folio,o.id_detenido,o.id_detencion;
            DECLARE @nuevos TABLE(tipo char(1));
            INSERT fiscalia.destino(folio,id_detenido,id_detencion,tipo,origen)
            OUTPUT inserted.tipo INTO @nuevos
            SELECT c.folio,c.id_detenido,c.id_detencion,c.tipo,'RND' FROM #cambios c
            WHERE c.tipo IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM fiscalia.destino d WITH(UPDLOCK,HOLDLOCK)
                WHERE d.folio=c.folio AND d.id_detenido=c.id_detenido AND d.id_detencion=c.id_detencion AND d.tipo=c.tipo);
            INSERT seguridad.bitacora(id_usuario,accion) VALUES(@usuario,'ACTUALIZAR_DESTINOS_FISCALIA');
            SELECT COUNT(CASE WHEN tipo='E' THEN 1 END),COUNT(CASE WHEN tipo='F' THEN 1 END),
                (SELECT COUNT(*) FROM #cambios WHERE tipo IS NULL) FROM @nuevos;
            """,new {usuario},tx,180,cancellationToken:token));
        await tx.CommitAsync(token);
        return cambios;
    }

    private static async Task CopiarClavesAsync(SqlConnection db, SqlTransaction tx, string tabla, string columna, IEnumerable<string> claves)
    {
        using var datos = new DataTable();
        datos.Columns.Add(columna, typeof(string));
        foreach(var clave in claves.Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            datos.Rows.Add(clave);
        await DatosRelacionales.CopiarAsync(db, tx, datos, tabla);
    }

    private static CoincidenciaRnd Agrupar(IEnumerable<FilaRnd> grupo)
    {
        var r = grupo.OrderByDescending(f => !string.IsNullOrWhiteSpace(f.Delito))
            .ThenByDescending(f => !string.IsNullOrWhiteSpace(f.IdPuesta))
            .ThenBy(f => f.IdDetencion, StringComparer.Ordinal).ThenBy(f => f.IdDetenido, StringComparer.Ordinal)
            .ThenBy(f => f.IdPuesta, StringComparer.Ordinal).ThenBy(f => f.NombrePr, StringComparer.Ordinal).First();
        var delitos = grupo.Select(f => f.Delito?.Trim()).OfType<string>().Where(d => d.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new(r.Folio,r.IdDetenido,r.IdDetencion,r.IdPuesta,r.NombrePr,r.NombreMp,r.FechaDetencion,
            r.Entidad,r.Fiscalia,r.Fuero, Municipio:r.Municipio, Autoridad:r.Autoridad, Motivo:r.Motivo, Tipo:r.Tipo)
        {
            Edad = r.Edad, FechaNacimiento = r.FechaNacimiento, Sexo = r.Sexo, Nacionalidad = r.Nacionalidad,
            Delito = delitos.Count == 1 ? delitos[0] : null,
            Instituciones = grupo.SelectMany(f => new[] {f.Institucion, f.InstitucionOficial}).OfType<string>()
                .Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray()
        };
    }
    public static IncidenciaValidacion Detallar(RegistroCarga registro, ResultadoCruceRnd resultado)
    {
        if(resultado.Revisiones.TryGetValue(registro.Fila, out var motivo))
            return new IncidenciaValidacion("Cruce", registro.Fila, "RND", "Por revisar", registro.FolioRnd, motivo);
        var normal = resultado.Filas.GetValueOrDefault(registro.Fila) ?? [];
        var fa = resultado.Administrativas.GetValueOrDefault(registro.Fila) ?? [];
        var coincidencias = normal.Count > 0 ? normal : fa;
        var estado = normal.Count > 0 ? "Localizado en RND normal" : fa.Count > 0 ? "Localizado en FA (no admisible)" : "No localizado";
        var fuente = normal.Count > 0 ? "Registro Nacional de Detenciones" : "Faltas administrativas";
        var detalle = coincidencias.Count == 0
            ? $"Sin coincidencia por folio o nombre. Corte del RND del {resultado.FechaFuente:dd/MM/yyyy}."
            : $"Fuente: {fuente}. Coincidencias: {coincidencias.Count}.\n" + string.Join("\n", coincidencias.Select(c =>
                $"Método: {c.Metodo}. Folio encontrado: {c.Folio}. Nombre PR: {c.NombrePr}. Nombre MP: {c.NombreMp}. " +
                $"Fecha: {c.FechaDetencion:dd/MM/yyyy}. Entidad: {c.Entidad}. Fiscalía: {c.Fiscalia}."));
        if(resultado.NombresConOtraFecha.Contains(registro.Fila))
            detalle += normal.Count > 0
                ? "\nLocalizado por nombre. La fecha de RND difiere de la informada o no está disponible."
                : "\nEl nombre coincide en faltas administrativas con otra fecha de detención.";
        return new IncidenciaValidacion("Cruce", registro.Fila, "RND", estado,
            $"Folio: {registro.FolioRnd}; nombre: {registro.NombreDetenido}; fecha: {registro.FechaDetencion:dd/MM/yyyy}", detalle);
    }

    private sealed class FilaRnd
    {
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
        public string Folio { get; set; } = "";
        public string IdDetenido { get; set; } = "";
        public string IdDetencion { get; set; } = "";
        public string? IdPuesta { get; set; }
        public string NombrePr { get; set; } = "";
        public string NombreMp { get; set; } = "";
        public DateTime? FechaDetencion { get; set; }
        public byte? IdEntidad { get; set; }
        public string Entidad { get; set; } = "";
        public string Fiscalia { get; set; } = "";
        public string Fuero { get; set; } = "";
    }
}
