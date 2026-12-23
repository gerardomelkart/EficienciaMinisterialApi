using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles="SUPER_USUARIO"), Route("api/reaperturas")]
public sealed class ReaperturasController(SqlConnectionFactory factory) : ControllerBase
{
    [HttpPost("fiscalia/actualizar-destinos")]
    public async Task<IActionResult> ActualizarDestinos([FromServices] CruceRndService rnd, CancellationToken token)
    {
        var usuario=(UsuarioInfo)HttpContext.Items["Usuario"]!;
        var cambios=await rnd.ActualizarDestinosAsync(usuario.Id,token);
        return Ok(new { cambios.Estatales,cambios.Federales,cambios.EnRevision });
    }

    [HttpGet]
    public async Task<IActionResult> Listar()
    {
        await using var db = await factory.AbrirAsync();
        return Ok(await db.QueryAsync("""
            SELECT 'Primer respondiente' modulo,c.folio,i.nombre alcance,c.periodo_inicio inicio,c.periodo_fin fin,c.reabierta
            FROM primer_respondiente.carga c JOIN catalogo.institucion i ON i.codigo=c.institucion WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable)
            ORDER BY inicio DESC, alcance, folio
            """));
    }

    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos()
    {
        await using var db = await factory.AbrirAsync();
        using var lector = await db.QueryMultipleAsync("""
            SELECT DISTINCT YEAR(periodo_inicio) anio FROM primer_respondiente.carga WHERE estado='CONFIRMADA' AND vigente=1 AND periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable) ORDER BY anio DESC;
            SELECT id,nombre FROM catalogo.entidad WHERE id BETWEEN 1 AND 32 ORDER BY nombre;
            SELECT DISTINCT i.codigo,i.nombre FROM catalogo.institucion i JOIN primer_respondiente.carga c
            ON c.institucion=i.codigo WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable) ORDER BY i.nombre;
            """);
        return Ok(new { anios = await lector.ReadAsync<int>(), entidades = await lector.ReadAsync(), corporaciones = await lector.ReadAsync() });
    }

    [HttpGet("consulta")]
    public async Task<IActionResult> Consultar(int? anio, int? mes, int? quincena, int? entidad, string? corporacion,
        string orden = "inicio", bool descendente = true, int pagina = 1, int tamano = 20)
    {
        if(anio is < 1 or > 9999 || mes is < 1 or > 12 || quincena is < 1 or > 2 || entidad is < 1 or > 32 ||
            pagina is < 1 or > 1000000 || tamano is not (20 or 50 or 100)) return BadRequest();
        var columna = orden switch {
            "inicio" => "inicio", "modulo" => "modulo", "alcance" => "alcance", "folio" => "folio",
            "reabierta" => "reabierta", _ => null
        };
        if(columna == null) return BadRequest();
        await using var db = await factory.AbrirAsync();
        using var resultado = await db.QueryMultipleAsync($"""
            SELECT modulo,folio,alcance,inicio,fin,reabierta INTO #filtradas FROM (
                SELECT N'Primer respondiente' modulo,c.folio,i.nombre alcance,c.periodo_inicio inicio,c.periodo_fin fin,c.reabierta
                FROM primer_respondiente.carga c JOIN catalogo.institucion i ON i.codigo=c.institucion
                WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable) AND (@corporacion IS NULL OR c.institucion=@corporacion)
                AND (@entidad IS NULL OR EXISTS(SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad=@entidad))
            ) entregas WHERE (@anio IS NULL OR YEAR(inicio)=@anio) AND (@mes IS NULL OR MONTH(inicio)=@mes)
                AND (@quincena IS NULL OR CASE WHEN DAY(inicio)<=15 THEN 1 ELSE 2 END=@quincena) OPTION(RECOMPILE);
            SELECT COUNT(*) FROM #filtradas;
            SELECT * FROM #filtradas ORDER BY {columna} {(descendente ? "DESC" : "ASC")}, {(columna == "folio" ? "inicio" : "folio")} ASC
            OFFSET @salto ROWS FETCH NEXT @tamano ROWS ONLY;
            """, new { anio, mes, quincena, entidad, corporacion, salto=(pagina-1)*tamano, tamano });
        return Ok(new { total=await resultado.ReadSingleAsync<int>(), filas=await resultado.ReadAsync() });
    }

    [HttpGet("fiscalia/actualizaciones")]
    public async Task<IActionResult> ConsultarActualizaciones()
    {
        await using var db = await factory.AbrirAsync();
        return Ok(new { permitidas = await db.QuerySingleAsync<bool>(PlantillaFiscaliaService.LeerBandera) });
    }

    public sealed record ConfiguracionFiscalia(bool Permitidas);

    [HttpPut("fiscalia/actualizaciones")]
    public async Task<IActionResult> ConfigurarActualizaciones(ConfiguracionFiscalia configuracion)
    {
        var usuario = (UsuarioInfo)HttpContext.Items["Usuario"]!;
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync();
        await db.ExecuteAsync("""
            UPDATE fiscalia.configuracion SET actualizaciones_permitidas=@Permitidas
            WHERE id=1 AND actualizaciones_permitidas<>@Permitidas;
            IF @@ROWCOUNT>0
                INSERT seguridad.bitacora(id_usuario,accion) VALUES(@Id,@Accion);
            """, new { configuracion.Permitidas, usuario.Id,
                Accion = configuracion.Permitidas ? "ACTIVAR_ACTUALIZACIONES_FISCALIA" : "DESACTIVAR_ACTUALIZACIONES_FISCALIA" }, tx);
        await tx.CommitAsync();
        return Ok(configuracion);
    }

    [HttpPost("{folio}")]
    public async Task<IActionResult> Reabrir(string folio)
    {
        await using var db = await factory.AbrirAsync();
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var usuario = (UsuarioInfo)HttpContext.Items["Usuario"]!;
        var periodo = await db.QuerySingleOrDefaultAsync<PeriodoInfo>("""
            SELECT periodo_inicio Inicio, periodo_fin Fin FROM primer_respondiente.carga
            WHERE folio=@folio AND estado='CONFIRMADA' AND vigente=1 AND periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable);
            """, new { folio }, tx);
        if(periodo == null) return NotFound();
        var bloqueo = await db.ExecuteScalarAsync<int>("""
            DECLARE @r int;
            EXEC @r=sys.sp_getapplock @Resource=@recurso,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
            SELECT @r;
            """, new { recurso=$"EM-FISCALIA-{periodo.Inicio:yyyyMMdd}-{periodo.Fin:yyyyMMdd}" }, tx);
        if(bloqueo < 0) return Conflict(new { mensaje="Hay una operación en curso. Intente nuevamente." });
        if(await db.ExecuteAsync("""
            UPDATE primer_respondiente.carga SET reabierta=1
            WHERE folio=@folio AND estado='CONFIRMADA' AND vigente=1 AND periodo_inicio IN (SELECT inicio FROM primer_respondiente.periodo_operable) AND reabierta=0;
            """,new { folio },tx)!=1)
            return Conflict(new { mensaje="La entrega ya fue reabierta o dejó de estar vigente. Actualice el listado." });
        await DatosRelacionales.InvalidarRespuestasFiscaliaAsync(db, tx, """
            SELECT r.id FROM primer_respondiente.registro r JOIN primer_respondiente.carga c ON c.id=r.id_carga
            WHERE c.folio=@folio AND c.vigente=1 AND c.reabierta=1
            """, new { folio }, "REAPERTURA_PR");
        await db.ExecuteAsync("INSERT seguridad.reapertura(modulo,folio,usuario) VALUES('PRIMER_RESPONDIENTE',@folio,@Id)", new { folio,usuario.Id },tx);
        await tx.CommitAsync();
        return NoContent();
    }
}
