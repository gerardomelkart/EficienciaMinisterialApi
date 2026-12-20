using System.Data;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.Data.SqlClient;

namespace EficienciaMinisterialAPI.Repositories;

public sealed class HistoricoRepository(SqlConnectionFactory factory)
{
    private const string Configuracion = """
        SELECT habilitada Habilitada, limite_filas LimiteFilas, CONVERT(bigint,version) Version
        FROM primer_respondiente.configuracion_historica WHERE id=1;
        """;
    private const string Pendientes = """
        FROM primer_respondiente.historico_fila f
        WHERE f.resultado='INCOMPLETA' AND NOT EXISTS
            (SELECT 1 FROM primer_respondiente.historico_fila x WHERE x.corrige=f.referencia)
        """;
    private const string Entregas = """
        SELECT c.id Id,c.institucion Institucion,c.periodo_inicio Inicio,c.folio Folio,c.total_registros Total,
            c.reabierta Reabierta,ISNULL(MAX(r.fila),0) UltimaFila,MAX(r.rnd_consultado_utc) Consulta
        FROM primer_respondiente.carga c
        LEFT JOIN primer_respondiente.registro r ON r.id_carga=c.id
        WHERE c.estado='CONFIRMADA' AND c.vigente=1
        GROUP BY c.id,c.institucion,c.periodo_inicio,c.folio,c.total_registros,c.reabierta
        ORDER BY c.id;
        """;

    public async Task<ConfiguracionHistorica> ConfiguracionAsync()
    {
        await using var db = await factory.AbrirAsync();
        return await db.QuerySingleAsync<ConfiguracionHistorica>(Configuracion);
    }

    public async Task<ConfiguracionHistorica> CambiarAsync(int usuario, bool habilitada, long version)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync();
        int cambios = await db.ExecuteAsync("""
            UPDATE primer_respondiente.configuracion_historica SET habilitada=@habilitada
            WHERE id=1 AND CONVERT(bigint,version)=@version
            """, new { habilitada, version }, tx);
        if(cambios == 0) throw new ConflictoHistorico("Cambió la configuración. Actualice la página.");
        await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion) VALUES(@usuario,@accion)",
            new { usuario, accion = habilitada ? "ACTIVAR_HISTORICO" : "DESACTIVAR_HISTORICO" }, tx);
        var actual = await db.QuerySingleAsync<ConfiguracionHistorica>(Configuracion, transaction:tx);
        await tx.CommitAsync();
        return actual;
    }

    public async Task<int> TotalPendientesAsync()
    {
        await using var db = await factory.AbrirAsync();
        return await db.ExecuteScalarAsync<int>("SELECT COUNT(*) " + Pendientes);
    }

    public async Task<List<OrigenHistorico>> PendientesAsync()
    {
        await using var db = await factory.AbrirAsync();
        return (await db.QueryAsync<OrigenHistorico>("""
            SELECT f.corporacion Corporacion,f.folio Folio,f.fecha_original FechaOriginal,f.fecha Fecha,
                f.autoridad Autoridad,f.nombre Nombre,f.entidad Entidad,f.fuero Fuero,f.referencia Corrige,f.detalle Motivo
            """ + " " + Pendientes + " ORDER BY f.lote,f.fila")).AsList();
    }

    public async Task<(HashSet<string> SinDato, DateTime Hoy, int Lotes, Dictionary<string,(byte Id,string Nombre)> Prefijos, Dictionary<string,string?> Equivalencias)> ReglasAsync(string hash)
    {
        await using var db = await factory.AbrirAsync();
        if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM primer_respondiente.historico_lote WHERE sha256=@hash",new { hash }) > 0)
            throw new ConflictoHistorico("Este archivo histórico ya fue confirmado.");
        var hoy = await db.ExecuteScalarAsync<DateTime>("SELECT CONVERT(date,SYSUTCDATETIME() AT TIME ZONE 'UTC' AT TIME ZONE 'Central Standard Time (Mexico)')");
        var sinDato = await db.QueryAsync<string>("SELECT valor FROM catalogo.sin_dato_rnd");
        var lotes = await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM primer_respondiente.historico_lote");
        var prefijos = await db.QueryAsync<(string Codigo, byte Id, string Nombre)>("""
            SELECT p.codigo, MIN(e.id), MIN(e.nombre)
            FROM catalogo.entidad e
            JOIN (
                SELECT siglas_renapo codigo,id FROM catalogo.entidad
                UNION ALL SELECT valor,id_entidad FROM catalogo.entidad_alias WHERE LEN(valor)=2
                UNION ALL SELECT capturada,entidad FROM catalogo.correccion_entidad_folio_rnd
            ) p ON p.id=e.id
            WHERE e.activo=1 AND e.permite_captura=1 AND LEN(p.codigo)=2
            GROUP BY p.codigo HAVING COUNT(DISTINCT e.id)=1
            """);
        var alias = await db.QueryAsync<(string Valor,string? Fuero)>("""
            SELECT a.valor,a.fuero FROM catalogo.equivalencia_historica a
            LEFT JOIN catalogo.fuero f ON f.codigo=a.fuero WHERE a.fuero IS NULL OR f.activo=1
            """);
        return (sinDato.Select(ReglasCruceRnd.Nombre).ToHashSet(),hoy,lotes,
            prefijos.ToDictionary(p => p.Codigo.Trim(), p => (p.Id,p.Nombre), StringComparer.OrdinalIgnoreCase),
            alias.ToDictionary(a => ExcelCargaService.Normalizar(a.Valor), a => a.Fuero));
    }

    public async Task<List<EntregaHistorica>> RevisarAsync(List<FilaHistorica> filas, IndiceHistorico indice)
    {
        await using var db = await factory.AbrirAsync();
        var entregas = (await db.QueryAsync<EntregaHistorica>(Entregas)).AsList();
        var bases = entregas.ToDictionary(e => (e.Institucion,e.Inicio));
        var previos = await db.QueryAsync<(string Corporacion, DateTime Fecha, string Nombre, string Folio,
            DateTime? FechaInicial, string? NombreInicial, string? FolioInicial, string Entrega, string? Detenido, string? Detencion)>("""
            SELECT r.corporacion,r.fecha_detencion,r.nombre_detenido,r.folio_rnd,r.fecha_detencion_original,
                r.nombre_detenido_original,r.folio_rnd_original,c.folio,m.id_detenido,m.id_detencion
            FROM primer_respondiente.registro r JOIN primer_respondiente.carga c ON c.id=r.id_carga
            LEFT JOIN primer_respondiente.coincidencia_rnd m ON m.registro=r.id AND r.estado_cruce='LOCALIZADO'
            WHERE c.estado='CONFIRMADA' AND c.vigente=1
            """, commandTimeout:120);
        foreach(var r in previos)
        {
            indice.Revisar(r.Corporacion,r.Fecha,r.Nombre,r.Folio,r.Entrega);
            if(r.FechaInicial.HasValue)
                indice.Revisar(r.Corporacion,r.FechaInicial.Value,r.NombreInicial ?? r.Nombre,r.FolioInicial ?? r.Folio,r.Entrega);
            indice.Localizado(r.Corporacion,r.Detenido,r.Detencion,r.Entrega);
        }

        var pendientes = (await db.QueryAsync<(Guid Referencia, byte[] Huella)>("SELECT f.referencia,f.huella " + Pendientes))
            .ToDictionary(p => p.Referencia,p => Convert.ToHexString(p.Huella));
        var huellas = (await db.QueryAsync<byte[]>("SELECT huella FROM primer_respondiente.historico_fila WHERE resultado IN ('INTEGRADA','EXCLUIDA')"))
            .Select(h => Convert.ToHexString(h)).ToHashSet();
        huellas.UnionWith(pendientes.Values);
        foreach(var f in filas)
        {
            if(f.Original.Corrige is Guid referencia && !pendientes.ContainsKey(referencia))
                throw new ConflictoHistorico($"Fila {f.Fila}. La referencia ya no está pendiente. Descargue las correcciones vigentes.");
            if(f.Resultado == "INTEGRADA" && bases.TryGetValue((f.Institucion!,f.Periodo!.Inicio),out var entrega))
            {
                f.FolioBase = entrega.Folio;
                if(entrega.Reabierta)
                    f.Marcar("INCOMPLETA","Quincena reabierta. Termine la reposición antes de incorporar esta fila.");
            }
            // La quincena puede volver a estar disponible aunque no haya cambiado la captura.
            var huella = Convert.ToHexString(f.Huella);
            bool reintento = f.Original.Corrige is Guid anterior && pendientes[anterior] == huella && f.Resultado == "INTEGRADA";
            if(!huellas.Add(huella) && !reintento)
            {
                // Una corrección que coincide con un registro ya integrado resuelve el pendiente
                // sin duplicar la entrega. Una fila que sigue incompleta conserva su referencia.
                if(f.Resultado == "INCOMPLETA") f.Corrige = null;
                f.Marcar("DUPLICADA","Fila repetida en el archivo o en un histórico anterior.");
                continue;
            }
            if(f.Resultado != "INTEGRADA") continue;
            var r = f.Registro!;
            if(indice.Revisar(r.Corporacion,r.FechaDetencion,r.NombreDetenido,r.FolioRnd,$"fila {f.Fila}") is string previa)
                f.Marcar("DUPLICADA",$"Ya reportada en {previa}.");
        }
        return entregas;
    }

    public async Task ConfirmarAsync(PrevioHistorico previo)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable);
        async Task Bloquear(string recurso)
        {
            int estado = await db.ExecuteScalarAsync<int>("""
                DECLARE @r int;
                EXEC @r=sys.sp_getapplock @Resource=@recurso,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
                SELECT @r;
                """, new { recurso },tx);
            if(estado < 0) throw new ConflictoHistorico("Hay una operación en curso. Intente nuevamente.");
        }
        await Bloquear("EM-CONFIRMAR-ENTREGA");
        var cfg = await db.QuerySingleAsync<ConfiguracionHistorica>(Configuracion,transaction:tx);
        if(!cfg.Habilitada || cfg.Version != previo.Version)
            throw new ConflictoHistorico("Cambió la habilitación. Vuelva a validar el histórico.");
        var integradas = previo.Filas.Where(f => f.Resultado == "INTEGRADA").ToList();
        var periodos = integradas.Select(f => f.Periodo!).DistinctBy(p => p.Id).OrderBy(p => p.Inicio).ToArray();
        foreach(var p in periodos) await Bloquear($"EM-FISCALIA-{p.Inicio:yyyyMMdd}-{p.Fin:yyyyMMdd}");
        var actuales = await db.QueryAsync<EntregaHistorica>(Entregas,transaction:tx,commandTimeout:120);
        if(!actuales.SequenceEqual(previo.Entregas))
            throw new ConflictoHistorico("Las entregas cambiaron. Descarte el previo y vuelva a validar.");
        var vigentes = (await db.QueryAsync<PeriodoInfo>("SELECT id,inicio,fin FROM primer_respondiente.periodo_operable",transaction:tx))
            .ToDictionary(p => p.Id);
        if(periodos.Any(p => !vigentes.TryGetValue(p.Id,out var v) || p.Inicio != v.Inicio || p.Fin != v.Fin))
            throw new ConflictoHistorico("Cambió el calendario. Vuelva a validar.");
        if(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM primer_respondiente.historico_lote",transaction:tx) != previo.LotesAnteriores)
            throw new ConflictoHistorico("Se confirmó otro histórico. Vuelva a validar este archivo.");
        if(integradas.Count > 0)
        {
            using var tablas = await db.QueryMultipleAsync("""
                SELECT codigo FROM catalogo.institucion WHERE activo=1 AND tipo='CORPORACION';
                SELECT id FROM catalogo.entidad WHERE activo=1 AND permite_captura=1;
                SELECT codigo FROM catalogo.fuero WHERE activo=1;
                """,transaction:tx);
            var instituciones = (await tablas.ReadAsync<string>()).ToHashSet();
            var entidades = (await tablas.ReadAsync<byte>()).ToHashSet();
            var fueros = (await tablas.ReadAsync<string>()).ToHashSet();
            if(integradas.Select(f => f.Registro!).Any(r => !instituciones.Contains(r.Corporacion) ||
                !entidades.Contains(r.Entidad) || r.TipoFuero.Length > 0 && !fueros.Contains(r.TipoFuero)))
                throw new ConflictoHistorico("Cambiaron los catálogos. Vuelva a validar.");
        }
        await db.ExecuteAsync("""
            INSERT primer_respondiente.historico_lote(id,usuario,archivo,sha256,total)
            VALUES(@Id,@Usuario,@Archivo,@Hash,@total);
            INSERT seguridad.bitacora(id_usuario,accion) VALUES(@Usuario,'CONFIRMAR_HISTORICO');
            """,new { previo.Id,previo.Usuario,previo.Archivo,previo.Hash,total=previo.Filas.Count },tx);

        var ids = new Dictionary<int,long>();
        foreach(var grupo in integradas.GroupBy(f => (f.Registro!.Corporacion,f.Periodo!.Inicio)))
        {
            var entrega = previo.Entregas.SingleOrDefault(e => (e.Institucion,e.Inicio) == grupo.Key);
            var periodo = grupo.First().Periodo!;
            var id = entrega?.Id ?? Guid.NewGuid();
            var parametros = new { id, previo.Usuario, previo.Archivo, previo.Hash,grupo.Key.Corporacion,
                periodo.Inicio,periodo.Fin,periodo=periodo.Id,total=grupo.Count() };
            if(entrega == null)
            {
                await db.ExecuteAsync("""
                    INSERT primer_respondiente.carga(id,id_usuario,institucion,nombre_archivo,sha256,id_periodo,periodo_inicio,
                        periodo_fin,estado,total_registros,confirmado_utc,folio)
                    VALUES(@id,@Usuario,@Corporacion,@Archivo,@Hash,@periodo,@Inicio,@Fin,'CONFIRMADA',@total,SYSUTCDATETIME(),
                        CONCAT('EM-PR-',YEAR(SYSUTCDATETIME()),'-',NEXT VALUE FOR primer_respondiente.folio_seq));
                    """,parametros,tx);
            }
            else if(entrega.Reabierta || await db.ExecuteAsync("""
                UPDATE primer_respondiente.carga SET total_registros=total_registros+@total,confirmado_utc=SYSUTCDATETIME()
                WHERE id=@id AND vigente=1 AND reabierta=0 AND estado='CONFIRMADA'
                """,parametros,tx) != 1)
                throw new ConflictoHistorico("La entrega ya no está disponible. Vuelva a validar.");

            await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion,id_carga) VALUES(@Usuario,'INTEGRAR_HISTORICO',@id)",parametros,tx);
            int desplazamiento = entrega?.UltimaFila ?? 0;
            using var tabla = CargaRepository.PrepararRegistros(id,grupo.Select(f => f.Registro!).ToArray());
            tabla.Columns.Add("estado_cruce",typeof(string));
            tabla.Columns.Add("rnd_tabla",typeof(string));
            tabla.Columns.Add("rnd_fecha_fuente",typeof(DateTime));
            tabla.Columns.Add("rnd_consultado_utc",typeof(DateTime));
            int posicion = 0;
            foreach(var f in grupo)
            {
                var row = tabla.Rows[posicion++];
                row["fila"] = checked(f.Fila + desplazamiento);
                row["estado_cruce"] = f.EstadoCruce!;
                row["rnd_tabla"] = f.Fuente!;
                row["rnd_fecha_fuente"] = f.FechaFuente!.Value;
                row["rnd_consultado_utc"] = f.Consultado!.Value;
            }
            await DatosRelacionales.CopiarAsync(db,tx,tabla,"primer_respondiente.registro");
            var nuevos = await db.QueryAsync<(long Id,int Fila)>(
                "SELECT id,fila FROM primer_respondiente.registro WHERE id_carga=@id AND fila>@desplazamiento",new { id,desplazamiento },tx);
            foreach(var nuevo in nuevos) ids.Add(nuevo.Fila-desplazamiento,nuevo.Id);
        }
        foreach(var lote in integradas.Where(f => f.Coincidencia != null).Chunk(3000))
            await DatosRelacionales.GuardarCrucesAsync(db,tx,lote.Select(f => (ids[f.Fila],new List<CoincidenciaRnd>{ f.Coincidencia! })));
        await GuardarOrigenAsync(db,tx,previo,ids);
        if(integradas.Count > 0)
            await db.ExecuteAsync(DatosRelacionales.ActualizarDuplicadosRnd,transaction:tx,commandTimeout:180);
        await tx.CommitAsync();
    }

    private static async Task GuardarOrigenAsync(SqlConnection db, SqlTransaction tx, PrevioHistorico previo, Dictionary<int,long> ids)
    {
        var pendientes = (await db.QueryAsync<Guid>("SELECT f.referencia " + Pendientes,transaction:tx)).ToHashSet();
        using var datos = new DataTable();
        datos.Columns.Add("lote",typeof(Guid));
        datos.Columns.Add("referencia",typeof(Guid));
        datos.Columns.Add("fila",typeof(int));
        datos.Columns.Add("corrige",typeof(Guid));
        datos.Columns.Add("huella",typeof(byte[]));
        datos.Columns.Add("fecha",typeof(DateTime));
        datos.Columns.Add("periodo",typeof(int));
        datos.Columns.Add("registro",typeof(long));
        foreach(string col in new[]{"corporacion","folio","fecha_original","autoridad","nombre","entidad","fuero","institucion",
            "resultado","detalle","fuente","fuente_fa","estado_cruce","metodo","folio_localizado"})
            datos.Columns.Add(col,typeof(string));
        foreach(var lote in previo.Filas.Chunk(3000))
        {
            datos.Clear();
            foreach(var f in lote)
            {
                var o = f.Original;
                if(o.Corrige is Guid referencia && !pendientes.Contains(referencia))
                    throw new ConflictoHistorico("Cambiaron las correcciones pendientes. Vuelva a validar.");
                datos.Rows.Add(previo.Id,f.Referencia,f.Fila,f.Corrige,f.Huella,o.Fecha,f.Periodo?.Id,
                    f.Resultado == "INTEGRADA" ? ids[f.Fila] : null,o.Corporacion,o.Folio,o.FechaOriginal,o.Autoridad,o.Nombre,
                    o.Entidad,o.Fuero,f.Institucion,f.Resultado,f.Detalle,f.Fuente,f.FuenteFa,f.EstadoCruce,
                    f.Coincidencia?.Metodo,f.Coincidencia?.Folio);
            }
            await DatosRelacionales.CopiarAsync(db,tx,datos,"primer_respondiente.historico_fila");
        }
    }
}

public sealed class ConflictoHistorico(string mensaje) : Exception(mensaje);
