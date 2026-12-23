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
    private static readonly string Entregas = $"""
        SELECT CONVERT(varchar(36), c.id) Id, 'Primer respondiente' Modulo, c.folio,
            c.id_usuario UsuarioId, u.usuario, c.periodo_inicio Inicio, c.periodo_fin Fin,
            c.confirmado_utc Fecha, CASE WHEN @EntidadConsulta IS NULL THEN c.total_registros ELSE
                (SELECT COUNT(*) FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.entidad=@EntidadConsulta) END Registros, c.institucion Alcance,
            (SELECT COUNT(*) FROM primer_respondiente.registro r WHERE r.id_carga=c.id AND r.estado_cruce='LOCALIZADO'
                AND (@EntidadConsulta IS NULL OR r.entidad=@EntidadConsulta)) Localizados,
            0 Recibidos, CAST(0 AS bit) Acumulada, CAST(NULL AS tinyint) EntidadFiscalia
        FROM primer_respondiente.carga c JOIN seguridad.usuario u ON u.id=c.id_usuario
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA' AND @ModuloConsulta IN ('PRIMER_RESPONDIENTE','AMBOS')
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
            CONCAT(CASE WHEN e.historica=1 THEN N'Histórico · ' ELSE N'' END,
                CASE WHEN e.entidad IS NULL THEN N'FGR · ' ELSE N'Estatal · ' END,
                COALESCE({DatosRelacionales.EntidadesEntregaFiscalia},n.nombre,N'Entidad sin registro')), 0, e.recibidos, e.acumulada, e.entidad
        FROM fiscalia.entrega e JOIN seguridad.usuario u ON u.id=e.usuario
        LEFT JOIN catalogo.entidad n ON n.id=e.entidad
        WHERE e.vigente=1 AND e.reabierta=0
          AND (@Rol='SUPER_USUARIO' OR (@Rol='CONSULTA' AND @ModuloConsulta IN ('FISCALIA','AMBOS') AND
              ((@Ambito='NACIONAL' AND (@ModuloConsulta='AMBOS' OR e.entidad IS NULL)) OR e.entidad=@EntidadConsulta))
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

    private static string Modulo(bool fiscalia) => fiscalia ? "Fiscalía" : "Primer respondiente";

    private static byte? EntidadConsulta(UsuarioInfo usuario) =>
        usuario.Ambito == "ESTATAL" ? usuario.Entidad : null;

    [HttpGet]
    public async Task<IActionResult> Consultar([FromQuery] bool? fiscalia = null)
    {
        await using var db = await factory.AbrirAsync();
        var entregas = await db.QueryAsync<Entrega>($"""
            WITH entregas AS ({Entregas})
            SELECT * FROM entregas WHERE @modulo IS NULL OR Modulo=@modulo
            ORDER BY Fecha DESC, Folio;
            """, new { UsuarioActivo = Usuario.Id, Usuario.Rol, Usuario.ModuloConsulta, Usuario.Ambito, Usuario.Institucion,
                EntidadConsulta = EntidadConsulta(Usuario), modulo = fiscalia is null ? null : Modulo(fiscalia.Value) });
        var filas = entregas.Select(e => new {
            e.Id, acuseModulo = e.Modulo, e.Modulo, e.Usuario, e.Inicio, e.Fin, e.Folio, e.Registros, e.Alcance,
            fecha = DateTime.SpecifyKind(e.Fecha, DateTimeKind.Utc)
        });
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
        if(fiscalia)
        {
            var entrega = new PlantillaFiscaliaService.Entrega(long.Parse(origen.Id), origen.Inicio, origen.Fin,
                origen.Fecha, origen.Recibidos, origen.Registros - origen.Recibidos, origen.EntidadFiscalia, origen.Acumulada) { Alcance = origen.Alcance };
            return File(AcuseCargaService.CrearFiscalia(entrega), "application/pdf", $"Acuse_{entrega.Folio}.pdf");
        }
        return File(AcuseCargaService.CrearPorPeriodo(entregas), "application/pdf",
            $"Acuse_{entregas[0].Inicio:yyyy-MM-dd}_al_{entregas[0].Fin:yyyy-MM-dd}.pdf");
    }

    internal static async Task<List<Entrega>> ObtenerAcuseAsync(SqlConnectionFactory factory, UsuarioInfo usuario, string id,
        bool fiscalia, int[]? entidadesPendientes = null)
    {
        await using var db = await factory.AbrirAsync();
        var entregas = (await db.QueryAsync<Entrega>($"""
            WITH entregas AS ({Entregas})
            SELECT * FROM entregas WHERE Id=@id AND Modulo=@modulo;
            """, new { UsuarioActivo = usuario.Id, usuario.Rol, usuario.ModuloConsulta, usuario.Ambito, usuario.Institucion, EntidadConsulta = EntidadConsulta(usuario), id, modulo = Modulo(fiscalia) })).ToList();
        foreach(var entrega in entregas.Where(e => e.Modulo == "Primer respondiente"))
        {
            var entidades = await db.QueryAsync<string>("""
                SELECT e.nombre FROM primer_respondiente.registro r
                JOIN catalogo.entidad e ON e.id=r.entidad
                WHERE r.id_carga=@Id AND (@Entidad IS NULL OR r.entidad=@Entidad)
                  AND (@Previa=0 OR r.estado_cruce NOT IN ('NO_LOCALIZADO','POR_REVISAR'))
                UNION
                SELECT nombre FROM catalogo.entidad WHERE id IN @Pendientes AND (@Entidad IS NULL OR id=@Entidad)
                ORDER BY nombre;
                """, new { Id = Guid.Parse(entrega.Id), Entidad = EntidadConsulta(usuario),
                    Previa = entidadesPendientes != null, Pendientes = entidadesPendientes ?? [] });
            entrega.Entidades = string.Join(", ", entidades);
        }
        return entregas;
    }
}
