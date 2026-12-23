using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;
using EficienciaMinisterialAPI.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EficienciaMinisterialAPI.Controllers;

[ApiController,Authorize(Roles="SUPER_USUARIO"),Route("api/historico/fiscalias")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class HistoricoFiscaliaController(HistoricoFiscaliaService servicio) : ControllerBase
{
    // El previo pertenece a la vista. No se guarda el archivo ni se comparte memoria entre usuarios.
    private static readonly SemaphoreSlim Turno=new(1,1);

    [HttpPost("validar")]
    public Task<IActionResult> Validar(IFormFile archivo,CancellationToken token) =>
        Procesar(archivo,null,false,false,false,token);

    [HttpPost("confirmar")]
    public Task<IActionResult> Confirmar(IFormFile archivo,[FromForm] string version,[FromForm] bool acepta,CancellationToken token) =>
        Procesar(archivo,version,true,false,acepta,token);

    [HttpPost("excel")]
    public Task<IActionResult> Excel(IFormFile archivo,[FromForm] string version,CancellationToken token) =>
        Procesar(archivo,version,false,true,false,token);

    private async Task<IActionResult> Procesar(IFormFile archivo,string? version,bool confirmar,bool excel,bool acepta,CancellationToken token)
    {
        var usuario=(UsuarioInfo)HttpContext.Items["Usuario"]!;
        if(usuario.Rol!="SUPER_USUARIO") return Forbid();
        if((confirmar && !acepta) || ((confirmar || excel) && string.IsNullOrEmpty(version)))
            return BadRequest(new {mensaje="Revise el archivo y acepte la confirmación."});
        if(!await Turno.WaitAsync(0,token)) return Conflict(new {mensaje="Hay otra revisión en curso. Intente nuevamente en unos momentos."});
        try
        {
            var r=await servicio.ProcesarAsync(archivo,usuario.Id,version,confirmar,token);
            if(excel) return File(HistoricoFiscaliaExcel.Exportar(r.Detalle),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","Revision_historico_fiscalias.xlsx");
            return Ok(new { r.Version,r.Total,r.Nuevas,r.Pendientes,r.Existentes,r.Excluidas,r.Asignaciones,
                r.Transferencias,r.Advertencias,r.Folios,detalle=confirmar?[]:r.Detalle.Where(d=>d.Resultado!="Ya respondida" && (d.Resultado!="Nueva" || d.Motivo!=""))
                    .OrderBy(d=>d.Resultado=="Sin integrar"?0:d.Resultado=="Con aviso"?1:2).Select(d=>new {d.Fila,d.Entidad,d.Folio,d.Resultado,d.Motivo,archivo=d.Entidad==""?d.Archivo:null}).ToArray() });
        }
        catch(ErrorFormatoCarga ex) { return BadRequest(new {mensaje=ex.Message}); }
        catch(ConflictoHistorico ex) { return Conflict(new {mensaje=ex.Message}); }
        finally { Turno.Release(); }
    }
}
