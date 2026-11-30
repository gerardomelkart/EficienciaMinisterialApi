using System.Text.Json;
using ClosedXML.Excel;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles="FISCALIA,SUPER_USUARIO,CONSULTA"), Route("api/informes/completo")]
public sealed class ReporteCompletoController(SqlConnectionFactory factory) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;
    private bool Nacional => Usuario.Rol == "SUPER_USUARIO" || Usuario.Ambito == "NACIONAL";
    private object Alcance(DateTime? inicio=null, byte? entidad=null, string? corporacion=null, int? anio=null, int? mes=null, int? quincena=null) => new { nacional=Nacional, asignada=Usuario.Entidad,
        institucion=Usuario.Institucion, inicio=inicio?.Date, entidad, corporacion, anio, mes, quincena };
    private const string Fuente = """
        FROM primer_respondiente.carga c JOIN primer_respondiente.registro r ON c.id=r.id_carga
        JOIN catalogo.entidad e ON e.id=r.entidad JOIN catalogo.institucion i ON i.codigo=c.institucion
        WHERE c.estado='CONFIRMADA' AND c.vigente=1 AND c.reabierta=0 AND (@nacional=1 OR r.entidad=@asignada)
        AND (@institucion IS NULL OR c.institucion=@institucion)
        """;
    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos()
    {
        await using var db=await factory.AbrirAsync();
        var periodos=await db.QueryAsync<PeriodoInfo>("SELECT DISTINCT c.periodo_inicio Inicio,c.periodo_fin Fin "+Fuente+" ORDER BY Inicio DESC",Alcance());
        var entidades=await db.QueryAsync("SELECT DISTINCT e.id,e.nombre "+Fuente+" ORDER BY e.nombre",Alcance());
        var corporaciones=await db.QueryAsync("SELECT DISTINCT i.codigo,i.nombre "+Fuente+" ORDER BY i.nombre",Alcance());
        return Ok(new {periodos,entidades,corporaciones,nacional=Nacional});
    }

    [HttpGet]
    public async Task<IActionResult> Consultar(DateTime? inicio=null, byte? entidad=null, bool excel=false, string? corporacion=null, string? texto=null, int? anio=null, int? mes=null, int? quincena=null)
    {
        if((inicio is null && anio is null) || anio is < 1 or > 9999 || mes is < 1 or > 12 || quincena is < 1 or > 2 || (!Nacional && entidad.HasValue && entidad!=Usuario.Entidad)) return BadRequest();
        await using var db=await factory.AbrirAsync();
        var registros=await db.QueryAsync<SeguimientoExcel.Fila>("""
            WITH base AS (SELECT r.id,c.folio Entrega,r.folio_rnd Folio,r.nombre_detenido Nombre,r.fecha_detencion Fecha,
                e.nombre Entidad,i.nombre Corporacion,r.estado_cruce Cruce,r.rnd_coincidencias Coincidencias,r.fila
            """+" "+Fuente+" AND (@inicio IS NULL OR c.periodo_inicio=@inicio) AND (@anio IS NULL OR YEAR(c.periodo_inicio)=@anio) AND (@mes IS NULL OR MONTH(c.periodo_inicio)=@mes) AND (@quincena IS NULL OR CASE WHEN DAY(c.periodo_inicio)<=15 THEN 1 ELSE 2 END=@quincena) AND (@entidad IS NULL OR r.entidad=@entidad) AND (@corporacion IS NULL OR c.institucion=@corporacion)) "+"""
            SELECT b.*, f.folio FolioFiscalia,f.datos Datos
            FROM base b OUTER APPLY (
                SELECT TOP (1) CONCAT('EM-FIS-',YEAR(t.inicio),'-',t.id) folio,s.datos
                FROM fiscalia.respuesta s JOIN fiscalia.entrega t ON s.entrega=t.id
                WHERE s.registro=b.id AND t.vigente=1 AND t.reabierta=0 AND (@nacional=1 OR t.entidad=@asignada OR t.entidad IS NULL)
                ORDER BY CASE WHEN t.entidad IS NULL THEN 1 ELSE 0 END, t.id DESC
            ) f ORDER BY b.Entidad,b.Corporacion,b.Entrega,b.fila,f.folio
            """,Alcance(inicio,entidad,corporacion,anio,mes,quincena),commandTimeout:180);
        var busqueda=texto?.Trim();
        var comparador=System.Globalization.CultureInfo.GetCultureInfo("es-MX").CompareInfo;
        var filas=registros.Select((r, indice)=>SeguimientoExcel.Proyectar(r, indice, true)).Where(fila=>string.IsNullOrEmpty(busqueda) || fila.Any(valor=>
            comparador.IndexOf(valor ?? "",busqueda,System.Globalization.CompareOptions.IgnoreCase |
                System.Globalization.CompareOptions.IgnoreNonSpace)>=0)).ToList();
        if(!excel) return Ok(new {columnas=SeguimientoExcel.Columnas,filas});
        if(filas.Count > XLHelper.MaxRowNumber - 2) return BadRequest(new {mensaje="Seleccione una entidad para reducir el número de registros."});
        return File(SeguimientoExcel.Crear(filas),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    }
}
