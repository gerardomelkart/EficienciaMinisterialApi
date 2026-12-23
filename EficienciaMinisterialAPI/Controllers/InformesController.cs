using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;
using EficienciaMinisterialAPI.Services;

namespace EficienciaMinisterialAPI.Controllers;
[ApiController]
[Authorize(Roles = "SUPER_USUARIO,PRIMER_RESPONDIENTE,CONSULTA_PR")]
[Route("api/informes/primer-respondiente")]
public sealed class InformesController(InformePrimerRespondienteRepository informes) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos() => Ok(await informes.CatalogosAsync(Usuario));

    [HttpGet]
    public async Task<IActionResult> Consultar([FromQuery] FiltrosInformePr filtros) => Ok(await informes.ConsultarAsync(Usuario, filtros));

    [HttpGet("excel")]
    public async Task<IActionResult> Excel([FromQuery] FiltrosInformePr filtros, [FromQuery] string tabla = "ambas")
    {
        var general = tabla == "ambas";
        var informe = await informes.ConsultarAsync(Usuario, filtros, true, general);
        if(informe.Totales.Registros == 0) return BadRequest(new { mensaje = "No hay registros para descargar con estos filtros." });
        if(general && informe.Totales.Registros > ClosedXML.Excel.XLHelper.MaxRowNumber - 2)
            return BadRequest(new { mensaje = "Acote los filtros para descargar el reporte en Excel." });
        var archivo = general
            ? SeguimientoExcel.Crear(informe.Registros.Select((r, indice) => SeguimientoExcel.Proyectar(new SeguimientoExcel.Fila {
                Corporacion = r.Corporacion, Entidad = r.Entidad, Entrega = r.FolioEntrega,
                Folio = r.FolioRnd, Nombre = r.NombreDetenido, Fecha = r.FechaDetencion,
                Cruce = r.EstadoCruce, Coincidencias = r.Coincidencias
            }, indice, false)).ToList(), incluirFiscalia:false)
            : InformePrimerRespondienteExcel.Crear(informe, tabla);
        return File(archivo,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            InformePrimerRespondienteExcel.NombreArchivo(informe));
    }
}
