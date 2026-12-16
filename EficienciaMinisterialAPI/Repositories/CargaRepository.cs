using Dapper;
using System.Data;
using System.Diagnostics;
using Microsoft.Data.SqlClient;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Repositories;
public sealed class CargaRepository(SqlConnectionFactory factory, ILogger<CargaRepository> logger)
{
    private const string Columnas = "id, folio, institucion, nombre_archivo AS NombreArchivo, periodo_inicio AS PeriodoInicio, periodo_fin AS PeriodoFin, estado, total_registros AS TotalRegistros, creado_utc AS CreadoUtc, confirmado_utc AS ConfirmadoUtc";

    public async Task<Guid> GuardarAsync(UsuarioInfo usuario, string nombre, string hash, int idPeriodo, List<RegistroCarga> registros, ResultadoCruceRnd? cruce = null, EntregaBase? anterior = null)
    {
        var reloj = Stopwatch.StartNew();
        await using var db = await factory.AbrirAsync();
        var conexionMs = reloj.ElapsedMilliseconds;
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
        var periodo = await db.QuerySingleOrDefaultAsync<PeriodoInfo>("""
            SELECT id, inicio, fin FROM primer_respondiente.periodo_operable WITH(HOLDLOCK) WHERE id=@idPeriodo
            """, new { idPeriodo }, tx);
        if(periodo == null)
        {
            throw new ArgumentException("Seleccione una quincena habilitada del año en curso o del anterior.");
        }
        var id = Guid.NewGuid();
        await db.ExecuteAsync("""
            INSERT primer_respondiente.carga(id, id_usuario, institucion, nombre_archivo, sha256, id_periodo, periodo_inicio, periodo_fin, estado, total_registros)
            VALUES(@id, @UsuarioId, @Institucion, @nombre, @hash, @idPeriodo, @inicio, @fin, 'VALIDADA', @total)
            """, new { id, UsuarioId = usuario.Id, usuario.Institucion, nombre, hash, idPeriodo, inicio = periodo.Inicio, fin = periodo.Fin, total = registros.Count }, tx);
        if(anterior != null)
        {
            var vinculo = new DynamicParameters(new { id, anterior.Entrega, anterior.Total, anterior.Reabierta });
            vinculo.Add("Consulta", anterior.Consulta, DbType.DateTime2);
            await db.ExecuteAsync("""
                INSERT primer_respondiente.aportacion(lote, entrega, total_anterior, ultima_consulta, reposicion)
                VALUES(@id,@Entrega,@Total,@Consulta,@Reabierta)
                """, vinculo, tx);
        }
        var preparacionMs = reloj.ElapsedMilliseconds - conexionMs;
        using var datos = PrepararRegistros(id, registros);
        if(cruce != null)
        {
            datos.Columns.Add("rnd_tabla", typeof(string));
            datos.Columns.Add("rnd_fecha_fuente", typeof(DateTime));
            datos.Columns.Add("rnd_consultado_utc", typeof(DateTime));
            datos.Columns.Add("estado_cruce", typeof(string));
            foreach(DataRow fila in datos.Rows)
            {
                fila["rnd_tabla"] = cruce.Tabla;
                fila["rnd_fecha_fuente"] = cruce.FechaFuente;
                fila["rnd_consultado_utc"] = DateTime.UtcNow;
                fila["estado_cruce"] = cruce.Estado((int)fila["fila"]);
            }
        }
        using var copia = new SqlBulkCopy(db, SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.FireTriggers, tx)
        {
            DestinationTableName = "primer_respondiente.registro"
        };
        foreach(DataColumn columna in datos.Columns)
        {
            copia.ColumnMappings.Add(columna.ColumnName, columna.ColumnName);
        }
        await copia.WriteToServerAsync(datos);
        if(cruce != null)
        {
            var filas = await db.QueryAsync<(long Id, int Fila)>(
                "SELECT id, fila FROM primer_respondiente.registro WHERE id_carga=@id", new { id }, tx);
            await DatosRelacionales.GuardarCrucesAsync(db, tx,
                filas.Select(f => (f.Id, cruce.Filas.GetValueOrDefault(f.Fila) ?? new List<CoincidenciaRnd>())));
        }
        var loteMs = reloj.ElapsedMilliseconds - conexionMs - preparacionMs;
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario, accion, id_carga) VALUES(@UsuarioId, 'VALIDAR_CARGA', @id)", new { UsuarioId = usuario.Id, id }, tx);
        await tx.CommitAsync();
        logger.LogInformation("Guardado de carga {IdCarga}: {Registros} registros; conexión {ConexionMs} ms; preparación {PreparacionMs} ms; lote {LoteMs} ms; total {TotalMs} ms", id, registros.Count, conexionMs, preparacionMs, loteMs, reloj.ElapsedMilliseconds);
        return id;
    }

    public sealed record EntregaBase(Guid Entrega, string Folio, int Total, bool Reabierta, DateTime? Consulta, bool Permitida);

    private static Task<EntregaBase?> EntregaAsync(SqlConnection db, SqlTransaction tx, UsuarioInfo usuario, PeriodoInfo periodo, string? institucion)
    {
        return db.QuerySingleOrDefaultAsync<EntregaBase>("""
            SELECT c.id Entrega, c.folio Folio, c.total_registros Total, c.reabierta Reabierta,
                (SELECT MAX(rnd_consultado_utc) FROM primer_respondiente.registro WHERE id_carga=c.id) Consulta,
                CONVERT(bit,CASE WHEN @Ambito='NACIONAL' OR (@Entidad IS NOT NULL AND NOT EXISTS(
                    SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad<>@Entidad))
                    THEN 1 ELSE 0 END) Permitida
            FROM primer_respondiente.carga c WITH(HOLDLOCK)
            WHERE c.institucion=@institucion AND c.estado='CONFIRMADA' AND c.vigente=1
                AND c.periodo_inicio=@Inicio AND c.periodo_fin=@Fin
            """, new { institucion, periodo.Inicio, periodo.Fin, usuario.Ambito, usuario.Entidad }, tx);
    }

    public static DataTable PrepararRegistros(Guid idCarga, IReadOnlyList<RegistroCarga> registros)
    {
        var datos = new DataTable();
        datos.Columns.Add("id_carga", typeof(Guid));
        datos.Columns.Add("fila", typeof(int));
        datos.Columns.Add("corporacion", typeof(string));
        datos.Columns.Add("folio_rnd", typeof(string));
        datos.Columns.Add("fecha_detencion", typeof(DateTime));
        datos.Columns.Add("autoridad_puesta", typeof(string));
        datos.Columns.Add("nombre_detenido", typeof(string));
        datos.Columns.Add("entidad", typeof(byte));
        datos.Columns.Add("tipo_fuero", typeof(string));
        datos.Columns.Add("folio_rnd_original", typeof(string));
        datos.Columns.Add("nombre_detenido_original", typeof(string));
        datos.Columns.Add("fecha_detencion_original", typeof(DateTime));
        datos.Columns.Add("entidad_original", typeof(byte));
        foreach(var registro in registros)
        {
            datos.Rows.Add(idCarga, registro.Fila, registro.Corporacion, registro.FolioRnd, registro.FechaDetencion,
                registro.AutoridadPuesta, registro.NombreDetenido, registro.Entidad, registro.TipoFuero, registro.FolioRndOriginal,
                registro.NombreDetenido, registro.FechaDetencion, registro.Entidad);
        }
        return datos;
    }

    // Se aplica únicamente el acceso elegido; no se mezclan instituciones ni entidades de otras asignaciones.
    private static string Filtro(UsuarioInfo usuario) => usuario.Rol == "SUPER_USUARIO"
        ? "1 = 1"
        : "(@Institucion IS NULL OR c.institucion = @Institucion) AND (@Ambito = 'NACIONAL' OR NOT EXISTS(SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga = c.id AND ((@Ambito = 'ESTATAL' AND r.entidad <> @Entidad))))";

    public async Task<IEnumerable<CargaInfo>> ListarAsync(UsuarioInfo usuario)
    {
        await using var db = await factory.AbrirAsync();
        return await db.QueryAsync<CargaInfo>($"SELECT TOP (200) {Columnas} FROM primer_respondiente.carga c WHERE c.estado = 'CONFIRMADA' AND c.vigente = 1 AND c.reabierta=0 AND {Filtro(usuario)} ORDER BY creado_utc DESC", usuario);
    }

    public async Task<CargaInfo?> ObtenerAsync(UsuarioInfo usuario, Guid id)
    {
        await using var db = await factory.AbrirAsync();
        return await db.QuerySingleOrDefaultAsync<CargaInfo>($"SELECT {Columnas} FROM primer_respondiente.carga c WHERE c.id = @id AND c.estado = 'CONFIRMADA' AND c.vigente=1 AND c.reabierta=0 AND {Filtro(usuario)}", new { id, usuario.Institucion, usuario.Ambito, usuario.Entidad });
    }

    public async Task<(EntregaBase? Anterior, List<ErrorFila> Errores, List<ErrorFila> Omitidos)> RevisarAsync(UsuarioInfo usuario, int idPeriodo, IReadOnlyList<RegistroCarga> registros)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
        var periodo = await db.QuerySingleOrDefaultAsync<PeriodoInfo>("SELECT id, inicio, fin FROM primer_respondiente.periodo WHERE id = @idPeriodo", new { idPeriodo }, tx);
        if(periodo == null) throw new ArgumentException("El periodo no existe.");
        var anterior = await EntregaAsync(db, tx, usuario, periodo, usuario.Institucion);
        if(anterior is { Permitida: false })
            return (null, [new(0, "ENTREGA", "La entrega vigente queda fuera de su alcance. Consulte al enlace nacional.")], []);
        await db.ExecuteAsync("""
            SELECT TOP (0) fila, corporacion, folio_rnd, fecha_detencion, nombre_detenido
            INTO #nuevos FROM primer_respondiente.registro;
            """, transaction: tx);
        using var datos = PrepararRegistros(Guid.Empty, registros);
        using(var copia = new SqlBulkCopy(db, SqlBulkCopyOptions.Default, tx))
        {
            copia.DestinationTableName = "#nuevos";
            foreach(var columna in new[] { "fila", "corporacion", "folio_rnd", "fecha_detencion", "nombre_detenido" })
            {
                copia.ColumnMappings.Add(columna, columna);
            }
            await copia.WriteToServerAsync(datos);
        }
        var errores = await ConsultarDuplicadosAsync(db, tx, "SELECT * FROM #nuevos", periodo, null);
        List<ErrorFila> omitidos = anterior is { Reabierta: false }
            ? await ConsultarDuplicadosAsync(db, tx, "SELECT * FROM #nuevos", periodo, null, anterior.Entrega)
            : [];
        await db.ExecuteAsync("DROP TABLE #nuevos;", transaction: tx);
        await tx.CommitAsync();
        return (anterior, errores, omitidos);
    }

    private static async Task<List<ErrorFila>> ConsultarDuplicadosAsync(SqlConnection db, SqlTransaction tx, string fuente, PeriodoInfo periodo, Guid? id, Guid? misma = null)
    {
        // fuente es una consulta interna fija, nunca texto recibido del usuario.
        var duplicados = await db.QueryAsync<DuplicadoInfo>($"""
            SELECT nuevo.fila, anterior.folio AS FolioEntrega, anterior.periodo_inicio AS Inicio,
                anterior.periodo_fin AS Fin, nuevo.folio_rnd AS FolioRnd, nuevo.nombre_detenido AS Nombre
            FROM ({fuente}) nuevo
            CROSS APPLY (
                SELECT TOP (1) c.folio, c.periodo_inicio, c.periodo_fin
                FROM primer_respondiente.registro previo
                JOIN primer_respondiente.carga c ON c.id = previo.id_carga
                WHERE c.estado = 'CONFIRMADA' AND c.vigente = 1
                    AND ((@misma IS NOT NULL AND c.id=@misma) OR (@misma IS NULL AND (c.periodo_inicio<>@Inicio OR c.periodo_fin<>@Fin)))
                    AND previo.corporacion = nuevo.corporacion
                    AND ((previo.fecha_detencion = nuevo.fecha_detencion
                    AND ((nuevo.folio_rnd <> '' AND previo.folio_rnd = nuevo.folio_rnd
                        AND (nuevo.nombre_detenido = '' OR previo.nombre_detenido = '' OR previo.nombre_detenido = nuevo.nombre_detenido))
                        OR (nuevo.nombre_detenido <> '' AND previo.nombre_detenido = nuevo.nombre_detenido)))
                    OR (@misma IS NOT NULL AND previo.fecha_detencion_original=nuevo.fecha_detencion
                        AND ((nuevo.nombre_detenido<>'' AND previo.nombre_detenido_original=nuevo.nombre_detenido)
                            OR (nuevo.folio_rnd<>'' AND previo.folio_rnd_original=nuevo.folio_rnd
                                AND (nuevo.nombre_detenido='' OR previo.nombre_detenido_original='')))))
                ORDER BY c.confirmado_utc DESC, c.id
            ) anterior
            ORDER BY nuevo.fila;
            """, new { misma, periodo.Inicio, periodo.Fin, id }, tx, commandTimeout: 180);
        return duplicados.Select(d => new ErrorFila(d.Fila, "REGISTRO_DUPLICADO",
            misma != null ? $"Ya existe en {d.FolioEntrega}. Se omite sin cambios. Para corregirlo solicite la reapertura de la quincena." :
            $"Información ya reportada en la entrega {d.FolioEntrega}, periodo {d.Inicio:dd/MM/yyyy} al {d.Fin:dd/MM/yyyy}. Corrija el archivo; no se permite reportarla nuevamente.",
            string.IsNullOrWhiteSpace(d.FolioRnd) ? d.Nombre : d.FolioRnd)).ToList();
    }

    private sealed class DuplicadoInfo
    {
        public int Fila { get; set; }
        public string FolioEntrega { get; set; } = "";
        public DateTime Inicio { get; set; }
        public DateTime Fin { get; set; }
        public string FolioRnd { get; set; } = "";
        public string Nombre { get; set; } = "";
    }

    public async Task<ResultadoConfirmacionCarga> ConfirmarAsync(UsuarioInfo usuario, Guid id, bool aceptaNoLocalizados = false, bool aceptaAgregar = false)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
        var periodoId = await db.ExecuteScalarAsync<int?>("SELECT id_periodo FROM primer_respondiente.carga WHERE id = @id", new { id }, tx);
        if(periodoId == null) return new(null);
        var bloqueoPeriodo = await db.ExecuteScalarAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=@recurso, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000;
            SELECT @r;
            """, new { recurso = "EM-CONFIRMAR-ENTREGA" }, tx);
        if(bloqueoPeriodo < 0) return new(null, Mensaje: "Hay otra entrega en curso para esta quincena. Intente nuevamente.");
        var estado = await db.QuerySingleOrDefaultAsync<string>("""
            SELECT estado FROM primer_respondiente.carga WITH (UPDLOCK, HOLDLOCK)
            WHERE id = @id AND vigente=1 AND id_usuario = @UsuarioId AND (@EsSuper = 1 OR institucion = @Institucion)
            """, new { id, UsuarioId = usuario.Id, usuario.Institucion, EsSuper = usuario.Rol == "SUPER_USUARIO" }, tx);
        if(estado == null)
        {
            return new(null);
        }
        // Revalidar el alcance actual: pudo cambiar desde la carga.
        var fuera = await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM primer_respondiente.registro WHERE id_carga = @id
            AND ((@Ambito = 'ESTATAL' AND entidad <> @Entidad))
            """, new { id, usuario.Ambito, usuario.Entidad }, tx);
        if(fuera > 0)
        {
            return new(null, Mensaje: "La carga queda fuera del alcance actual del usuario.");
        }
        if(estado == "VALIDADA")
        {
            var periodo = await db.QuerySingleAsync<PeriodoInfo>("SELECT id, inicio, fin FROM primer_respondiente.periodo WHERE id = @periodoId", new { periodoId }, tx);
            var bloqueoRnd = await db.ExecuteScalarAsync<int>("""
                DECLARE @r int;
                EXEC @r=sys.sp_getapplock @Resource=@recurso,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
                SELECT @r;
                """, new { recurso = $"EM-FISCALIA-{periodo.Inicio:yyyyMMdd}-{periodo.Fin:yyyyMMdd}" }, tx);
            if(bloqueoRnd < 0) return new(null, Mensaje: "Hay otra confirmación en curso. Intente nuevamente.");
            var institucion = await db.QuerySingleAsync<string>("SELECT institucion FROM primer_respondiente.carga WHERE id=@id", new { id }, tx);
            var anterior = await EntregaAsync(db, tx, usuario, periodo, institucion);
            var prevista = await db.QuerySingleOrDefaultAsync<(Guid Entrega, int Total, bool Reabierta, DateTime? Consulta)?>("""
                SELECT entrega, total_anterior, reposicion, ultima_consulta
                FROM primer_respondiente.aportacion WHERE lote=@id
                """, new { id }, tx);
            if(anterior?.Entrega != prevista?.Entrega || anterior?.Total != prevista?.Total
                || anterior?.Reabierta != prevista?.Reabierta || anterior?.Consulta != prevista?.Consulta || anterior is { Permitida: false })
                return new(null, Mensaje: "La entrega o su alcance cambió. Vuelva a validar el archivo antes de confirmar.");
            if(anterior is { Reabierta: false } && !aceptaAgregar)
                return new(null, Mensaje: "Confirme que desea agregar registros a la quincena ya cargada.");
            if(await DatosRelacionales.ConflictoDeFoliosAsync(db, tx, id, pendientes: false))
                return new(null, Mensaje: "Un folio se asignó a otra detención después de la vista previa. Vuelva a validar el archivo.");
            var noLocalizados = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM primer_respondiente.registro WHERE id_carga = @id AND estado_cruce <> 'LOCALIZADO'", new { id }, tx);
            if(noLocalizados > 0 && !aceptaNoLocalizados)
            {
                return new(null, Mensaje: $"Debe aceptar expresamente los {noLocalizados} registros no localizados en RND.");
            }
            // Serializa la confirmación del mismo archivo, incluso entre usuarios distintos.
            var recurso = await db.ExecuteScalarAsync<string>("""
                SELECT CONCAT('EM-CARGA-', institucion, '-', id_periodo, '-', sha256)
                FROM primer_respondiente.carga WHERE id = @id
                """, new { id }, tx);
            var bloqueo = await db.ExecuteScalarAsync<int>("""
                DECLARE @resultado int;
                EXEC @resultado = sys.sp_getapplock @Resource = @recurso,
                    @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
                SELECT @resultado;
                """, new { recurso }, tx);
            if(bloqueo < 0)
            {
                return new(null, Mensaje: "Hay otra confirmación en curso. Intente nuevamente.");
            }
            var duplicada = await db.ExecuteScalarAsync<bool>("""
                SELECT CAST(CASE WHEN EXISTS(
                    SELECT 1 FROM primer_respondiente.carga original
                    JOIN primer_respondiente.carga nueva ON nueva.id = @id
                    WHERE original.id <> nueva.id AND original.estado = 'CONFIRMADA' AND original.vigente=1 AND original.reabierta=0
                        AND original.institucion = nueva.institucion
                        AND original.id_periodo = nueva.id_periodo AND original.sha256 = nueva.sha256
                ) THEN 1 ELSE 0 END AS bit)
                """, new { id }, tx);
            if(duplicada)
            {
                return new(null, Mensaje: "Este archivo ya fue confirmado para la corporación y periodo seleccionados. Consulte la carga existente.");
            }
            var habilitado = await db.ExecuteScalarAsync<bool>("""
                SELECT CAST(CASE WHEN EXISTS(
                    SELECT 1 FROM primer_respondiente.periodo_operable WITH(UPDLOCK,HOLDLOCK) WHERE id=@periodoId
                ) THEN 1 ELSE 0 END AS bit)
                """, new { periodoId }, tx);
            if(!habilitado)
            {
                return new(null, Mensaje: "El periodo no está habilitado. Vuelva a validar el archivo con un periodo disponible.");
            }
            var repetidos = await ConsultarDuplicadosAsync(db, tx,
                "SELECT * FROM primer_respondiente.registro WHERE id_carga = @id", periodo, id);
            if(repetidos.Count > 0)
            {
                return new(null, "La carga no puede continuar: contiene información ya reportada en otro periodo.", repetidos);
            }
            if(anterior is { Reabierta: false })
            {
                var duplicados = await ConsultarDuplicadosAsync(db, tx,
                    "SELECT * FROM primer_respondiente.registro WHERE id_carga = @id", periodo, id, anterior.Entrega);
                if(duplicados.Count > 0)
                    return new(null, "Hay registros ya entregados. Vuelva a validar el archivo.", duplicados);

                // Mover únicamente el lote nuevo conserva las claves de registro, cruces y respuestas existentes.
                await db.ExecuteAsync("""
                    DECLARE @offsetFila int = (SELECT MAX(fila) FROM primer_respondiente.registro WHERE id_carga=@entrega);
                    UPDATE primer_respondiente.registro SET id_carga=@entrega, fila=fila+@offsetFila WHERE id_carga=@id;
                    DECLARE @nuevos int=@@ROWCOUNT;
                    IF @nuevos=0 OR @nuevos<>(SELECT total_registros FROM primer_respondiente.carga WHERE id=@id)
                        THROW 51022, 'El lote no está completo.', 1;
                    UPDATE primer_respondiente.carga SET total_registros=total_registros+@nuevos, confirmado_utc=SYSUTCDATETIME()
                    WHERE id=@entrega;
                    UPDATE primer_respondiente.carga SET vigente=0 WHERE id=@id;
                    UPDATE primer_respondiente.aportacion SET aplicada_utc=SYSUTCDATETIME(), desplazamiento=@offsetFila WHERE lote=@id;
                    INSERT seguridad.bitacora(id_usuario,accion,id_carga) VALUES(@UsuarioId,'AGREGAR_REGISTROS',@id);
                    IF @aceptaNoLocalizados=1 INSERT seguridad.bitacora(id_usuario,accion,id_carga) VALUES(@UsuarioId,'ACEPTAR_NO_LOCALIZADOS_RND',@id);
                    """, new { id, anterior.Entrega, UsuarioId=usuario.Id, aceptaNoLocalizados }, tx);
                id = anterior.Entrega;
            }
            else
            {
                await db.ExecuteAsync("""
                    UPDATE primer_respondiente.carga SET vigente = 0, reabierta=0
                    WHERE (id_periodo = @periodoId OR (id_periodo IS NULL AND periodo_inicio=@Inicio AND periodo_fin=@Fin)) AND institucion = (SELECT institucion FROM primer_respondiente.carga WHERE id = @id)
                        AND estado = 'CONFIRMADA' AND vigente = 1 AND reabierta=1 AND id <> @id;
                    UPDATE primer_respondiente.aportacion SET aplicada_utc=SYSUTCDATETIME() WHERE lote=@id;
                    UPDATE primer_respondiente.carga SET estado = 'CONFIRMADA', confirmado_utc = SYSUTCDATETIME(),
                        folio = CONCAT('EM-PR-', YEAR(SYSUTCDATETIME()), '-', NEXT VALUE FOR primer_respondiente.folio_seq)
                    WHERE id = @id;
                    INSERT seguridad.bitacora(id_usuario, accion, id_carga) VALUES(@UsuarioId, 'CONFIRMAR_CARGA', @id);
                    IF @aceptaNoLocalizados = 1 INSERT seguridad.bitacora(id_usuario, accion, id_carga) VALUES(@UsuarioId, 'ACEPTAR_NO_LOCALIZADOS_RND', @id);
                    """, new { id, UsuarioId = usuario.Id, aceptaNoLocalizados, periodoId, periodo.Inicio, periodo.Fin }, tx);
            }
            await db.ExecuteAsync(DatosRelacionales.ActualizarDuplicadosRnd, transaction: tx);
        }
        var carga = await db.QuerySingleAsync<CargaInfo>($"SELECT {Columnas} FROM primer_respondiente.carga WHERE id = @id", new { id }, tx);
        await tx.CommitAsync();
        return new(carga);
    }

    private static string Borrador(UsuarioInfo usuario) => $"""
        c.id=@id AND c.id_usuario=@UsuarioId AND c.estado='VALIDADA' AND c.vigente=1
        AND (@Super=1 OR c.institucion=@Institucion) AND {Filtro(usuario)}
        """;

    private static object AccesoBorrador(UsuarioInfo usuario, Guid id) =>
        new { id, UsuarioId=usuario.Id, Super=usuario.Rol=="SUPER_USUARIO", usuario.Institucion, usuario.Ambito, usuario.Entidad };

    public async Task<List<FilaPrevio>> PrevioAsync(UsuarioInfo usuario, Guid id)
    {
        await using var db = await factory.AbrirAsync();
        return (await db.QueryAsync<FilaPrevio>($"""
            SELECT c.periodo_inicio Inicio, c.periodo_fin Fin, i.nombre Corporacion,
                CASE WHEN r.id_carga=c.id THEN N'Nuevo' ELSE N'Confirmado' END Origen,
                r.fila Fila, r.folio_rnd Folio, r.fecha_detencion Fecha, r.autoridad_puesta Autoridad,
                r.nombre_detenido Nombre, e.nombre Entidad, COALESCE(f.nombre,r.tipo_fuero,'') Fuero,
                r.estado_cruce Estado, r.rnd_fecha_fuente Fuente, {DatosRelacionales.CoincidenciasRnd} Coincidencias
            FROM primer_respondiente.carga c WITH(HOLDLOCK)
            LEFT JOIN primer_respondiente.aportacion a ON a.lote=c.id
            LEFT JOIN primer_respondiente.carga b WITH(HOLDLOCK) ON b.id=a.entrega
                AND b.institucion=c.institucion AND b.estado='CONFIRMADA' AND b.vigente=1
                AND b.reabierta=a.reposicion AND b.total_registros=a.total_anterior
            JOIN primer_respondiente.registro r ON r.id_carga=c.id OR (a.reposicion=0 AND r.id_carga=b.id)
            JOIN catalogo.institucion i ON i.codigo=c.institucion
            JOIN catalogo.entidad e ON e.id=r.entidad
            LEFT JOIN catalogo.fuero f ON f.codigo=r.tipo_fuero
            WHERE {Borrador(usuario)}
              AND (a.lote IS NULL OR (b.id IS NOT NULL AND a.aplicada_utc IS NULL
                AND (a.ultima_consulta IS NULL OR a.ultima_consulta=(SELECT MAX(rnd_consultado_utc) FROM primer_respondiente.registro WHERE id_carga=b.id))
                AND (@Super=1 OR @Ambito='NACIONAL' OR (@Entidad IS NOT NULL AND NOT EXISTS(
                    SELECT 1 FROM primer_respondiente.registro x WHERE x.id_carga=b.id AND x.entidad<>@Entidad)))))
            ORDER BY CASE WHEN r.id_carga=c.id THEN 1 ELSE 0 END, r.fila
            """, AccesoBorrador(usuario,id), commandTimeout:180)).AsList();
    }

    public async Task<bool> DescartarAsync(UsuarioInfo usuario, Guid id)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync();
        var descartada = await db.ExecuteScalarAsync<bool>($"""
            UPDATE c SET vigente=0 FROM primer_respondiente.carga c WITH(UPDLOCK)
            WHERE {Borrador(usuario)};
            IF @@ROWCOUNT=0 BEGIN SELECT 0; RETURN; END;
            DELETE m FROM primer_respondiente.coincidencia_rnd m
                JOIN primer_respondiente.registro r ON r.id=m.registro WHERE r.id_carga=@id;
            DELETE FROM primer_respondiente.registro WHERE id_carga=@id;
            DELETE FROM primer_respondiente.aportacion WHERE lote=@id AND aplicada_utc IS NULL;
            INSERT seguridad.bitacora(id_usuario,accion,id_carga) VALUES(@UsuarioId,'DESCARTAR_CARGA',@id);
            SELECT 1;
            """, AccesoBorrador(usuario,id), tx, commandTimeout:180);
        await tx.CommitAsync();
        return descartada;
    }

    public sealed record DatosAcuse(CargaInfo Carga, string Usuario, string Entidades, int Localizados);

    public async Task<DatosAcuse?> ObtenerParaAcuseAsync(UsuarioInfo usuario, Guid id)
    {
        await using var db = await factory.AbrirAsync();
        using var datos = await db.QueryMultipleAsync($"""
            SELECT {Columnas} FROM primer_respondiente.carga c WHERE c.id = @id AND {Filtro(usuario)}
            AND ((c.estado = 'CONFIRMADA' AND c.vigente=1 AND c.reabierta=0) OR (c.estado = 'VALIDADA' AND c.vigente=1 AND c.id_usuario = @UsuarioId AND @PuedeCargar = 1));
            DECLARE @base uniqueidentifier;
            SELECT @base=a.entrega FROM primer_respondiente.aportacion a
            JOIN primer_respondiente.carga c ON c.id=a.entrega
            WHERE a.lote=@id AND a.reposicion=0 AND a.aplicada_utc IS NULL AND c.vigente=1 AND c.reabierta=0
                AND c.total_registros=a.total_anterior AND {Filtro(usuario)}
                AND (a.ultima_consulta IS NULL OR a.ultima_consulta=(SELECT MAX(rnd_consultado_utc)
                    FROM primer_respondiente.registro WHERE id_carga=a.entrega));
            SELECT u.usuario, c.folio, c.total_registros FROM primer_respondiente.carga c
            JOIN seguridad.usuario u ON u.id=c.id_usuario WHERE c.id=COALESCE(@base,@id);
            SELECT COUNT(*) FROM primer_respondiente.registro WHERE id_carga IN (@id,@base) AND estado_cruce='LOCALIZADO';
            SELECT DISTINCT e.nombre FROM primer_respondiente.registro r
                JOIN catalogo.entidad e ON e.id=r.entidad WHERE r.id_carga IN (@id,@base) ORDER BY e.nombre;
            SELECT COUNT(*) FROM primer_respondiente.aportacion WHERE lote=@id AND reposicion=0;
            """, new { id, UsuarioId = usuario.Id, usuario.Institucion, usuario.Ambito, usuario.Entidad, PuedeCargar = usuario.Rol is "SUPER_USUARIO" or "PRIMER_RESPONDIENTE" });
        var carga = await datos.ReadSingleOrDefaultAsync<CargaInfo>();
        if(carga == null) return null;
        var titular = await datos.ReadSingleAsync<(string Usuario, string? Folio, int Total)>();
        var localizados = await datos.ReadSingleAsync<int>();
        var entidades = await datos.ReadAsync<string>();
        if(await datos.ReadSingleAsync<int>() > 0)
        {
            if(titular.Folio == null) return null;
            carga.Folio = titular.Folio;
            carga.TotalRegistros += titular.Total;
        }
        return new(carga, titular.Usuario, string.Join(", ", entidades), localizados);
    }

    public async Task<IEnumerable<RegistroDescarga>> RegistrosAsync(UsuarioInfo usuario, Guid id)
    {
        await using var db = await factory.AbrirAsync();
        return await db.QueryAsync<RegistroDescarga>($"""
            SELECT r.corporacion, r.folio_rnd AS FolioRnd, r.fecha_detencion AS FechaDetencion,
                r.autoridad_puesta AS AutoridadPuesta, r.nombre_detenido AS NombreDetenido,
                e.nombre AS Entidad, COALESCE(f.nombre, r.tipo_fuero) AS TipoFuero
            FROM primer_respondiente.registro r
            JOIN primer_respondiente.carga c ON c.id = r.id_carga
            JOIN catalogo.entidad e ON e.id = r.entidad
            LEFT JOIN catalogo.fuero f ON f.codigo = r.tipo_fuero
            WHERE c.id = @id AND c.estado = 'CONFIRMADA' AND c.vigente = 1 AND c.reabierta=0 AND {Filtro(usuario)} ORDER BY r.fila
            """, new { id, usuario.Institucion, usuario.Ambito, usuario.Entidad });
    }
}
