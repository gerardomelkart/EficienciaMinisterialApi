using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController]
[Authorize(Roles = "PRIMER_RESPONDIENTE,FISCALIA,SUPER_USUARIO")]
[Route("api/historial/cargas")]
public sealed class HistorialController(SqlConnectionFactory factory) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Consultar()
    {
        var usuario = (UsuarioInfo)HttpContext.Items["Usuario"]!;
        await using var db = await factory.AbrirAsync();
        var filas = await db.QueryAsync("""
            SELECT CONVERT(varchar(36), c.id) AS id, 'Primer respondiente' AS modulo,
                   c.folio, u.usuario, c.periodo_inicio AS inicio, c.periodo_fin AS fin,
                   TODATETIMEOFFSET(c.confirmado_utc, '+00:00') AS fecha, c.total_registros AS registros
            FROM primer_respondiente.carga c JOIN seguridad.usuario u ON u.id=c.id_usuario
            WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0
              AND (@Rol='SUPER_USUARIO' OR (@Rol='PRIMER_RESPONDIENTE' AND c.id_usuario=@Id
                   AND (@Institucion IS NULL OR c.institucion=@Institucion)
                   AND (@Ambito='NACIONAL' OR (@Ambito='ESTATAL' AND @Entidad IS NOT NULL AND NOT EXISTS
                       (SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad<>@Entidad)))))
            UNION ALL
            SELECT CONVERT(varchar(36), e.id), 'Fiscalía', CONCAT('EM-FIS-',YEAR(e.inicio),'-',e.id),
                   u.usuario, e.inicio, e.fin, TODATETIMEOFFSET(e.fecha, '+00:00'), e.recibidos+e.no_recibidos
            FROM fiscalia.entrega e JOIN seguridad.usuario u ON u.id=e.usuario
            WHERE e.vigente=1 AND e.reabierta=0
              AND (@Rol='SUPER_USUARIO' OR (@Rol='FISCALIA' AND e.usuario=@Id
                   AND ((@Ambito='NACIONAL' AND e.entidad IS NULL) OR (@Ambito='ESTATAL' AND e.entidad=@Entidad))))
            ORDER BY fecha DESC, folio DESC
            """, new { usuario.Id, usuario.Rol, usuario.Institucion, usuario.Entidad, usuario.Ambito });
        Response.Headers.CacheControl = "no-store";
        return Ok(filas);
    }
}
