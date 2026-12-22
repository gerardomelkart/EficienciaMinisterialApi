using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController, Authorize(Roles = "SUPER_USUARIO"), Route("api/historico")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HistoricoController(HistoricoRepository datos, ProcesoHistorico proceso, LimitesCarga limites) : ControllerBase
{
    private int Usuario => ((UsuarioInfo)HttpContext.Items["Usuario"]!).Id;
    private const string TipoExcel = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly SemaphoreSlim Exportacion = new(1,1);
    public sealed record Cambio(bool Habilitada, long Version);
    public sealed record Confirmacion(bool Acepta);

    [HttpGet]
    public async Task<IActionResult> Estado()
    {
        var config = await datos.ConfiguracionAsync();
        var trabajo = proceso.Consultar(Usuario,config.Version);
        return Ok(new { config.Habilitada,config.LimiteFilas,config.Version,limites.MaximoBytes,
            pendientes = config.Habilitada ? await datos.TotalPendientesAsync() : 0,
            trabajo = config.Habilitada ? trabajo : null });
    }

    [HttpPut("habilitacion")]
    public async Task<IActionResult> Cambiar(Cambio cambio)
    {
        try
        {
            var config = await datos.CambiarAsync(Usuario,cambio.Habilitada,cambio.Version);
            proceso.Consultar(Usuario,config.Version);
            return Ok(config);
        }
        catch(ConflictoHistorico ex) { return Conflict(new { mensaje = ex.Message }); }
    }

    [HttpPost("validar")]
    public async Task<IActionResult> Validar(IFormFile archivo)
    {
        var config = await datos.ConfiguracionAsync();
        if(!config.Habilitada) return Forbid();
        var nombre = Path.GetFileName(archivo.FileName.Replace('\\','/'));
        if(archivo.Length <= 0 || archivo.Length > limites.MaximoBytes || nombre.Length > 255 ||
            !Path.GetExtension(nombre).Equals(".xlsx",StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { mensaje = $"Seleccione la plantilla histórica .xlsx de hasta {limites.MaximoBytes:N0} bytes." });
        using var memoria = new MemoryStream((int)archivo.Length);
        await archivo.CopyToAsync(memoria,HttpContext.RequestAborted);
        try { return Accepted(proceso.Iniciar(Usuario,config,nombre,memoria.GetBuffer())); }
        catch(ConflictoHistorico ex) { return Conflict(new { mensaje = ex.Message }); }
    }

    [HttpGet("{id:guid}/detalle")]
    public async Task<IActionResult> Detalle(Guid id, string? categoria, string? corporacion, int? anio, int pagina = 1)
    {
        var config = await datos.ConfiguracionAsync();
        if(!config.Habilitada) return Forbid();
        var previo = proceso.Obtener(Usuario,id,config.Version,false);
        if(previo == null) return NotFound();
        const int cantidad = 25;
        var filas = previo.Filas.Where(f =>
            (categoria == null || (categoria == "Advertencias" ? f.TieneAviso : f.Categoria == categoria))
            && (corporacion == null || (f.Institucion ?? "Por identificar") == corporacion)
            && (anio == null || (f.Periodo?.Inicio.Year ?? 0) == anio)).ToList();
        int paginas = Math.Max(1,(filas.Count + cantidad - 1) / cantidad);
        pagina = Math.Clamp(pagina,1,paginas);
        return Ok(new { total = filas.Count, pagina, paginas,
            filas = filas.Skip((pagina-1)*cantidad).Take(cantidad).Select(HistoricoExcel.Detallar) });
    }

    [HttpGet("{id:guid}/previo")]
    public async Task<IActionResult> Descargar(Guid id, string tipo = "previo")
    {
        var config = await datos.ConfiguracionAsync();
        if(!config.Habilitada) return Forbid();
        var previo = proceso.Obtener(Usuario,id,config.Version,false);
        if(previo == null) return NotFound();
        if(!await Exportacion.WaitAsync(0)) return Conflict(new { mensaje = "Ya se está generando un Excel." });
        try
        {
            if(tipo == "advertencias")
                return File(HistoricoExcel.Advertencias(previo.Filas),TipoExcel,"Advertencias_historico.xlsx");
            if(tipo == "incompletas")
            {
                var filas = previo.Filas.Where(f => f.Resultado == "INCOMPLETA")
                    .Select(f => f.Original with { Origen = $"Carga {previo.Numero} · fila {f.Fila}", Motivo = f.Detalle }).ToList();
                if(filas.Count == 0) return NotFound();
                return File(HistoricoExcel.Correcciones(filas),TipoExcel,"Datos_insuficientes.xlsx");
            }
            return File(HistoricoExcel.Exportar(previo),TipoExcel,"PREVIO_Historico_RND.xlsx");
        }
        finally { Exportacion.Release(); }
    }

    [HttpGet("correcciones")]
    public async Task<IActionResult> Correcciones()
    {
        if(!(await datos.ConfiguracionAsync()).Habilitada) return Forbid();
        if(!await Exportacion.WaitAsync(0)) return Conflict(new { mensaje = "Ya se está generando un Excel." });
        try
        {
            var pendientes = await datos.PendientesAsync();
            if(pendientes.Count == 0) return NotFound();
            return File(HistoricoExcel.Correcciones(pendientes),TipoExcel,"Correcciones_historico.xlsx");
        }
        finally { Exportacion.Release(); }
    }

    [HttpPost("{id:guid}/mantener")]
    public async Task<IActionResult> Mantener(Guid id)
    {
        var config = await datos.ConfiguracionAsync();
        if(!config.Habilitada) return Forbid();
        return proceso.Obtener(Usuario,id,config.Version,false) == null ? NotFound() : NoContent();
    }

    [HttpPost("{id:guid}/descartar")]
    public IActionResult Descartar(Guid id) => proceso.Descartar(Usuario,id) ? NoContent() : NotFound();

    [HttpPost("{id:guid}/confirmar")]
    public async Task<IActionResult> Confirmar(Guid id, Confirmacion solicitud)
    {
        if(!solicitud.Acepta) return BadRequest(new { mensaje = "Revise y acepte el resumen del histórico." });
        var config = await datos.ConfiguracionAsync();
        if(!config.Habilitada) return Forbid();
        var previo = proceso.Obtener(Usuario,id,config.Version,true);
        if(previo == null) return Conflict(new { mensaje = "El previo no está disponible. Actualice el estado." });
        bool confirmado = false;
        try
        {
            await datos.ConfirmarAsync(previo);
            confirmado = true;
            return NoContent();
        }
        catch(ConflictoHistorico ex) { return Conflict(new { mensaje = ex.Message }); }
        finally { proceso.Terminar(id,confirmado); }
    }
}
