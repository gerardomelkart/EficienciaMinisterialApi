using System.Text.Json;
using ClosedXML.Excel;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles = "SUPER_USUARIO,CONSULTA,FISCALIA,PRIMER_RESPONDIENTE")]
[Route("api/informes/detenciones")]
public sealed class DetencionesController(SqlConnectionFactory factory, CruceRndService rnd) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    private object Filtros(int? anio = null, int? mes = null, int? quincena = null, byte? entidad = null) => new
    {
        nacional = Usuario.Rol == "SUPER_USUARIO" || Usuario.Ambito == "NACIONAL",
        asignada = Usuario.Entidad,
        primerRespondiente = Usuario.Rol == "PRIMER_RESPONDIENTE",
        institucion = Usuario.Institucion,
        anio, mes, quincena, entidad
    };

    private const string Fuente = """
        FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON r.id_carga=c.id
        JOIN catalogo.entidad e ON e.id=r.entidad
        LEFT JOIN catalogo.fuero f ON f.codigo=r.tipo_fuero
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0
          AND (@nacional=1 OR r.entidad=@asignada)
          AND (@primerRespondiente=0 OR c.institucion=@institucion)
        """;

    [HttpGet("filtros")]
    public async Task<IActionResult> Catalogos()
    {
        await using var db = await factory.AbrirAsync();
        var anios = await db.QueryAsync<int>("SELECT DISTINCT YEAR(c.periodo_inicio) anio " + Fuente + " ORDER BY anio DESC", Filtros());
        var entidades = await db.QueryAsync("SELECT DISTINCT e.id,e.nombre " + Fuente + " ORDER BY e.nombre", Filtros());
        return Ok(new { anios, entidades });
    }

    [HttpGet]
    public async Task<IActionResult> Descargar(int? anio, int? mes, int? quincena, byte? entidad)
    {
        if(anio is < 1 or > 9999 || mes is < 1 or > 12 || quincena is < 1 or > 2)
            return BadRequest(new { mensaje = "Seleccione un periodo válido." });

        List<DetencionesExcel.Registro> registros;
        await using(var db = await factory.AbrirAsync())
        {
            registros = (await db.QueryAsync<DetencionesExcel.Registro>("""
                SELECT c.institucion Corporacion, r.folio_rnd FolioActual,
                    COALESCE(r.folio_rnd_original,r.folio_rnd) FolioOriginal,
                    r.fecha_detencion Fecha, r.autoridad_puesta Autoridad, r.nombre_detenido Nombre,
                    e.nombre Entidad, COALESCE(f.nombre,r.tipo_fuero) Fuero,
                    r.delito_detencion Delito, c.periodo_inicio Inicio, c.periodo_fin Fin,
                    r.estado_cruce Estado, r.rnd_coincidencias Coincidencias
                """ + " " + Fuente + " " + """
                  AND (@entidad IS NULL OR r.entidad=@entidad)
                  AND (@anio IS NULL OR YEAR(c.periodo_inicio)=@anio)
                  AND (@mes IS NULL OR MONTH(c.periodo_inicio)=@mes)
                  AND (@quincena IS NULL OR CASE WHEN DAY(c.periodo_inicio)<=15 THEN 1 ELSE 2 END=@quincena)
                ORDER BY c.periodo_inicio DESC,c.institucion,c.id,r.fila
                """, Filtros(anio, mes, quincena, entidad), commandTimeout: 180)).AsList();
        }

        var cruces = registros.Select(r => r.Estado == "LOCALIZADO"
            ? JsonSerializer.Deserialize<List<CoincidenciaRnd>>(r.Coincidencias ?? "[]") ?? []
            : new List<CoincidenciaRnd>()).ToArray();

        // Las cargas anteriores conservan sus coincidencias. Completar atributos solo
        // cuando el registro diario contiene los mismos IDs que se guardaron al cruzar.
        var anteriores = cruces.SelectMany((lista, indice) => lista
            .Where(c => !c.IncluyeDetalleDetenciones && !string.IsNullOrWhiteSpace(c.Folio)
                && !string.IsNullOrWhiteSpace(c.IdDetenido) && !string.IsNullOrWhiteSpace(c.IdDetencion))
            .Select(c => (indice, c))).GroupBy(x => x.c.Folio).ToArray();
        foreach(var lote in anteriores.Chunk(2000))
        {
            var solicitudes = lote.Select((grupo, fila) => new RegistroCarga(fila + 1, "", grupo.Key,
                registros[grupo.First().indice].Fecha, "", "", 0, "")).ToArray();
            var actuales = await rnd.CruzarNormalAsync(solicitudes);
            for(var fila = 0; fila < lote.Length; fila++)
            {
                var coincidencias = actuales.Filas.GetValueOrDefault(fila + 1) ?? [];
                foreach(var (indice, anterior) in lote[fila])
                {
                    var mismos = coincidencias.Where(c => c.IdDetenido == anterior.IdDetenido &&
                        c.IdDetencion == anterior.IdDetencion && c.IdPuesta == anterior.IdPuesta).ToArray();
                    if(mismos.Length == 0) continue;
                    cruces[indice].Remove(anterior);
                    cruces[indice].AddRange(mismos.Select(c => c with { Metodo = anterior.Metodo }));
                }
            }
        }

        var filas = DetencionesExcel.Proyectar(registros, cruces).Take(XLHelper.MaxRowNumber).ToList();
        if(filas.Count >= XLHelper.MaxRowNumber)
            return BadRequest(new { mensaje = "Acote el periodo o la entidad para reducir el número de registros." });
        Response.Headers.CacheControl = "no-store";
        return File(DetencionesExcel.Crear(filas), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Detenciones.xlsx");
    }
}
