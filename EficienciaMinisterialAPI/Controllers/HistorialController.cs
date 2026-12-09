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
            0 Recibidos, CAST(0 AS bit) Acumulada, CAST(NULL AS tinyint) EntidadFiscalia
        FROM primer_respondiente.carga c JOIN seguridad.usuario u ON u.id=c.id_usuario
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA'
              AND (@Institucion IS NULL OR @Institucion=c.institucion)
              AND (@Ambito='NACIONAL' OR EXISTS (
                  SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad=@EntidadConsulta)))
              OR (@Rol='PRIMER_RESPONDIENTE' AND c.id_usuario=@UsuarioActivo
              AND (@Institucion IS NULL OR c.institucion=@Institucion)
              AND (@Ambito='NACIONAL' OR (@Ambito='ESTATAL' AND @EntidadConsulta IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad<>@EntidadConsulta)))))
        UNION ALL
        SELECT CONVERT(varchar(36), e.id), N'Fiscalía', CONCAT('EM-FIS-',YEAR(e.inicio),'-',e.id),
            e.usuario, u.usuario, e.inicio, e.fin, e.fecha, e.recibidos+e.no_recibidos,
            COALESCE(n.nombre,N'Nacional'), 0, e.recibidos, e.acumulada, e.entidad
        FROM fiscalia.entrega e JOIN seguridad.usuario u ON u.id=e.usuario
        LEFT JOIN catalogo.entidad n ON n.id=e.entidad
        WHERE e.vigente=1 AND e.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA' AND (@Ambito='NACIONAL' OR e.entidad=@EntidadConsulta))
              OR (@Rol='FISCALIA' AND (
                  (@Ambito='ESTATAL' AND e.entidad=@EntidadConsulta)
                  OR (@Ambito='NACIONAL' AND e.entidad IS NULL AND e.usuario=@UsuarioActivo))))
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
        public byte? EntidadFiscalia { get; set; }
        public bool Acumulada { get; set; }
        public string Entidades { get; set; } = "";
    }

    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    private static byte? EntidadConsulta(UsuarioInfo usuario) =>
        usuario.Ambito == "ESTATAL" ? usuario.Entidad : null;

    [HttpGet]
    public async Task<IActionResult> Consultar()
    {
        await using var db = await factory.AbrirAsync();
        var entregas = await db.QueryAsync<Entrega>(Entregas, new { UsuarioActivo = Usuario.Id, Usuario.Rol, Usuario.Ambito, Usuario.Institucion, EntidadConsulta = EntidadConsulta(Usuario) });
        var filas = entregas.GroupBy(e => (e.UsuarioId, e.Inicio, e.Fin, Lote: e.Acumulada ? e.Id : null)).Select(g =>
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
        var origen = entregas[0];
        if(origen.Acumulada)
        {
            var entrega = new PlantillaFiscaliaService.Entrega(long.Parse(origen.Id), origen.Inicio, origen.Fin,
                origen.Fecha, origen.Recibidos, origen.Registros - origen.Recibidos, origen.EntidadFiscalia, Acumulada: true);
            return File(AcuseCargaService.CrearFiscalia(entrega), "application/pdf", $"Acuse_{entrega.Folio}.pdf");
        }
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
                AND ((origen.Acumulada=0 AND e.Acumulada=0) OR (origen.Modulo=e.Modulo AND origen.Id=e.Id))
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
