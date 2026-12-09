using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController]
[Authorize(Roles = "SUPER_USUARIO,FISCALIA")]
[Route("api/fiscalias")]
public sealed class FiscaliasController(PlantillaFiscaliaService plantillas) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    private UsuarioInfo UsuarioCarga(byte? entidad) => entidad is null ? Usuario : new UsuarioInfo
    {
        Id = Usuario.Id, Rol = Usuario.Rol, Ambito = "ESTATAL", Entidad = entidad
    };

    private bool EntidadPermitida(byte? entidad) =>
        entidad is null || (Usuario.Rol == "SUPER_USUARIO" && entidad is >= 1 and <= 32);

    [HttpGet("avisos")]
    public async Task<IActionResult> Avisos([FromQuery] long desde = 0)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        if(desde < 0) return BadRequest();
        Response.Headers.CacheControl = "no-store";
        return Ok(await plantillas.AvisosAsync(Usuario, desde));
    }

    [HttpGet("catalogos")]
    public async Task<IActionResult> Catalogos([FromQuery] byte? entidad = null)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        if(!EntidadPermitida(entidad)) return BadRequest(new { mensaje = "Entidad no permitida para este acceso." });
        var usuarioCarga = UsuarioCarga(entidad);
        return Ok(await plantillas.CatalogosAsync(usuarioCarga));
    }

    [HttpGet("plantilla")]
    public async Task<IActionResult> Plantilla([FromQuery] byte? entidad = null)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        if(!EntidadPermitida(entidad)) return BadRequest(new { mensaje = "Entidad no permitida para este acceso." });
        var usuarioCarga = UsuarioCarga(entidad);
        var archivo = await plantillas.DescargarAsync(usuarioCarga);
        if(archivo == null) return BadRequest(new { mensaje = "No hay detenciones disponibles para su ámbito." });
        return File(archivo, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "Plantilla_Fiscalia_Acumulada.xlsx");
    }

    [HttpPost("errores/excel")]
    public IActionResult DescargarErrores(List<IncidenciaFiscalia> errores)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        if(errores.Count is 0 or > 1048575) return BadRequest();
        using var libro = new ClosedXML.Excel.XLWorkbook();
        var hoja = libro.AddWorksheet("Errores");
        hoja.Cell(1, 1).InsertData(new[] { new[] { "Fila del Excel", "Campo", "Detalle" } });
        for(int i = 0; i < errores.Count; i++)
        {
            var error = errores[i];
            if(error.Fila is int fila) hoja.Cell(i + 2, 1).Value = fila;
            else hoja.Cell(i + 2, 1).Value = "General";
            hoja.Cell(i + 2, 2).Value = error.Campo;
            hoja.Cell(i + 2, 3).Value = error.Detalle;
        }
        hoja.Row(1).Style.Font.Bold = true;
        hoja.Columns(1, 3).AdjustToContents();
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return File(salida.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    }

    [HttpPost("validar")]
    [RequestSizeLimit(32 * 1024 * 1024)]
    public Task<IActionResult> Validar(IFormFile archivo, [FromQuery] byte? entidad = null)
        => Procesar(archivo, false, entidad);

    [HttpPost("confirmar")]
    [RequestSizeLimit(32 * 1024 * 1024)]
    public Task<IActionResult> Confirmar(IFormFile archivo, [FromQuery] byte? entidad = null)
        => Procesar(archivo, true, entidad);

    [HttpGet("entregas/{id:long}/acuse")]
    public async Task<IActionResult> Acuse(long id, [FromServices] EficienciaMinisterialAPI.Data.SqlConnectionFactory factory)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        var entrega = await plantillas.AcuseAsync(Usuario, id);
        if(entrega == null) return NotFound();
        if(entrega.Acumulada)
            return File(AcuseCargaService.CrearFiscalia(entrega), "application/pdf", $"Acuse_{entrega.Folio}.pdf");
        var consolidado = await HistorialController.ObtenerAcuseAsync(factory, Usuario, id.ToString(), true);
        if(consolidado.Count > 0)
            return File(AcuseCargaService.CrearPorPeriodo(consolidado), "application/pdf",
                $"Acuse_{consolidado[0].Inicio:yyyy-MM-dd}_al_{consolidado[0].Fin:yyyy-MM-dd}.pdf");
        return File(AcuseCargaService.CrearFiscalia(entrega), "application/pdf", $"Acuse_Fiscalia_{entrega.Inicio:dd-MM-yyyy}_al_{entrega.Fin:dd-MM-yyyy}.pdf");
    }

    private async Task<IActionResult> Procesar(IFormFile archivo, bool confirmar, byte? entidad)
    {
        if(!PlantillaFiscaliaService.TieneAcceso(Usuario)) return Forbid();
        if(!EntidadPermitida(entidad)) return BadRequest(new { mensaje = "Entidad no permitida para este acceso." });
        var usuarioCarga = UsuarioCarga(entidad);
        if(archivo.Length == 0 || !string.Equals(Path.GetExtension(archivo.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { mensaje = "Seleccione un archivo .xlsx." });
        using var entrada = archivo.OpenReadStream();
        ClosedXML.Excel.XLWorkbook libro;
        try { libro = new ClosedXML.Excel.XLWorkbook(entrada); }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            return BadRequest(new { mensaje = "No se pudo leer el Excel. Use la plantilla descargada." });
        }
        using(libro)
        {
            if(confirmar)
            {
                var (entrega, revision) = await plantillas.ConfirmarAsync(usuarioCarga, libro);
                if(entrega != null) return Ok(entrega);
                return Conflict(new { mensaje = revision.Errores.FirstOrDefault()?.Detalle ?? "Revise el archivo antes de confirmar.", revision });
            }
            var (filas, opciones, actualizaciones) = await plantillas.ObtenerDatosAsync(usuarioCarga);
            var resultado = ValidacionFiscalia.Revisar(libro, filas, opciones, acumulada: true, actualizaciones: actualizaciones);
            byte[]? previo = null;
            if(resultado.Errores.Count == 0)
            {
                var procesadas = filas.Where(f => resultado.Respuestas.ContainsKey(f.IdRegistro)).ToList();
                var entidadAcuse = usuarioCarga.Ambito == "ESTATAL" ? usuarioCarga.Entidad : null;
                previo = AcuseCargaService.CrearFiscalia(new(0, procesadas.Min(f => f.PeriodoInicio),
                    procesadas.Max(f => f.PeriodoFin), DateTime.UtcNow, resultado.Recibidos, resultado.NoRecibidos, entidadAcuse)
                    { Acumulada = true }, previo: true);
            }
            return Ok(new { resultado.Omitidos, resultado.Esperados, resultado.Recibidos, resultado.NoRecibidos, resultado.Errores, previo });
        }
    }
}
