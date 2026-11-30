using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController]
[Authorize(Roles = "PRIMER_RESPONDIENTE,FISCALIA,SUPER_USUARIO,CONSULTA")]
[Route("api/historial/cargas")]
public sealed class HistorialController(SqlConnectionFactory factory) : ControllerBase
{
    private const string Entregas = """
        SELECT CONVERT(varchar(36), c.id) Id, 'Primer respondiente' Modulo, c.folio,
            c.id_usuario UsuarioId, u.usuario, c.periodo_inicio Inicio, c.periodo_fin Fin,
            c.confirmado_utc Fecha, CASE WHEN @EntidadConsulta IS NULL THEN c.total_registros ELSE
                (SELECT COUNT(*) FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad=@EntidadConsulta) END Registros, c.institucion Alcance,
            (SELECT COUNT(*) FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.estado_cruce='LOCALIZADO'
                AND (@EntidadConsulta IS NULL OR r.entidad=@EntidadConsulta)) Localizados,
            0 Recibidos
        FROM primer_respondiente.carga c JOIN seguridad.usuario u ON u.id=c.id_usuario
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA'
              AND (@Institucion IS NULL OR @Institucion=c.institucion)
              AND (@Ambito='NACIONAL' OR EXISTS (
                  SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad=@EntidadConsulta)))
              OR (c.id_usuario=@UsuarioActivo AND EXISTS (
              SELECT 1 FROM seguridad.usuario_acceso a WHERE a.id_usuario=@UsuarioActivo AND a.rol='PRIMER_RESPONDIENTE'
              AND (a.institucion IS NULL OR a.institucion=c.institucion) AND (a.ambito='NACIONAL' OR (a.ambito='ESTATAL' AND a.entidad IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad<>a.entidad))))))
        UNION ALL
        SELECT CONVERT(varchar(36), e.id), N'Fiscalía', CONCAT('EM-FIS-',YEAR(e.inicio),'-',e.id),
            e.usuario, u.usuario, e.inicio, e.fin, e.fecha, e.recibidos+e.no_recibidos,
            COALESCE(n.nombre,N'Nacional'), 0, e.recibidos
        FROM fiscalia.entrega e JOIN seguridad.usuario u ON u.id=e.usuario
        LEFT JOIN catalogo.entidad n ON n.id=e.entidad
        WHERE e.vigente=1 AND e.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA' AND (@Ambito='NACIONAL' OR e.entidad=@EntidadConsulta))
              OR (e.usuario=@UsuarioActivo AND EXISTS (
              SELECT 1 FROM seguridad.usuario_acceso a WHERE a.id_usuario=@UsuarioActivo AND a.rol='FISCALIA'
              AND ((a.ambito='NACIONAL' AND e.entidad IS NULL) OR (a.ambito='ESTATAL' AND a.entidad=e.entidad)))))
        """;

    public sealed class Entrega
    {
        public string Id { get; set; } = "";
        public string Modulo { get; set; } = "";
        public string Folio { get; set; } = "";
        public int UsuarioId { get; set; }
        public string Usuario { get; set; } = "";
        public DateTime Inicio { get; set; }
        public DateTime Fin { get; set; }
        public DateTime Fecha { get; set; }
        public int Registros { get; set; }
        public string Alcance { get; set; } = "";
        public int Localizados { get; set; }
        public int Recibidos { get; set; }
        public string Entidades { get; set; } = "";
    }

    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    private static byte? EntidadConsulta(UsuarioInfo usuario) =>
        usuario.Rol == "CONSULTA" && usuario.Ambito == "ESTATAL" ? usuario.Entidad : null;

    [HttpGet]
    public async Task<IActionResult> Consultar()
    {
        await using var db = await factory.AbrirAsync();
        var entregas = await db.QueryAsync<Entrega>(Entregas, new { UsuarioActivo = Usuario.Id, Usuario.Rol, Usuario.Ambito, Usuario.Institucion, EntidadConsulta = EntidadConsulta(Usuario) });
        var filas = entregas.GroupBy(e => (e.UsuarioId, e.Inicio, e.Fin)).Select(g =>
        {
            var primera = g.OrderBy(e => e.Fecha).ThenBy(e => e.Folio).First();
            return new {
                id = primera.Id, acuseModulo = primera.Modulo, primera.Usuario, primera.Inicio, primera.Fin,
                modulo = string.Join(" / ", g.Select(e => e.Modulo).Distinct()),
                folio = primera.Folio, registros = g.Sum(e => (long)e.Registros),
                fecha = DateTime.SpecifyKind(g.Max(e => e.Fecha), DateTimeKind.Utc)
            };
        }).OrderByDescending(e => e.fecha);
        Response.Headers.CacheControl = "no-store";
        return Ok(filas);
    }

    [HttpGet("{id}/acuse")]
    public async Task<IActionResult> Acuse(string id, [FromQuery] bool fiscalia = false)
    {
        var entregas = await ObtenerAcuseAsync(factory, Usuario, id, fiscalia);
        if(entregas.Count == 0) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return File(AcuseCargaService.CrearPorPeriodo(entregas), "application/pdf",
            $"Acuse_{entregas[0].Inicio:yyyy-MM-dd}_al_{entregas[0].Fin:yyyy-MM-dd}.pdf");
    }

    internal static async Task<List<Entrega>> ObtenerAcuseAsync(SqlConnectionFactory factory, UsuarioInfo usuario, string id, bool fiscalia)
    {
        await using var db = await factory.AbrirAsync();
        var entregas = (await db.QueryAsync<Entrega>($"""
            WITH entregas AS ({Entregas})
            SELECT e.* FROM entregas e JOIN entregas origen ON origen.UsuarioId=e.UsuarioId
                AND origen.Inicio=e.Inicio AND origen.Fin=e.Fin
            WHERE origen.Id=@id AND origen.Modulo=@modulo
            ORDER BY e.Fecha,e.Folio;
            """, new { UsuarioActivo = usuario.Id, usuario.Rol, usuario.Ambito, usuario.Institucion, EntidadConsulta = EntidadConsulta(usuario), id, modulo = fiscalia ? "Fiscalía" : "Primer respondiente" })).ToList();
        foreach(var entrega in entregas.Where(e => e.Modulo == "Primer respondiente"))
        {
            var entidades = await db.QueryAsync<string>("""
                SELECT DISTINCT e.nombre FROM primer_respondiente.registro r
                JOIN catalogo.entidad e ON e.id=r.entidad
                WHERE r.id_carga=@Id AND (@Entidad IS NULL OR r.entidad=@Entidad) ORDER BY e.nombre;
                """, new { Id = Guid.Parse(entrega.Id), Entidad = EntidadConsulta(usuario) });
            entrega.Entidades = string.Join(", ", entidades);
        }
        return entregas;
    }
}
