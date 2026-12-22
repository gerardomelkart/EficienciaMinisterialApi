using System.IO.Compression;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using EficienciaMinisterialAPI.Repositories;

namespace EficienciaMinisterialAPI.Controllers;
[ApiController]
[Authorize(Roles = "PRIMER_RESPONDIENTE,SUPER_USUARIO")]
[Route("api/primer-respondiente")]
public sealed class CargasController(ExcelCargaService excel, CargaRepository cargas, UsuarioRepository usuarios, LimitesCarga limites, CatalogoRepository catalogos, CruceRndService rnd) : ControllerBase
{
    private UsuarioInfo Usuario => (UsuarioInfo)HttpContext.Items["Usuario"]!;

    [HttpGet("plantilla")]
    public async Task<IActionResult> Plantilla()
    {
        var catalogo = await catalogos.ObtenerCapturaAsync();
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("PLANTILLA");
        for(var i = 0; i < ExcelCargaService.Encabezados.Length; i++)
        {
            hoja.Cell(1, i + 1).Value = ExcelCargaService.CampoLegible(ExcelCargaService.Encabezados[i]);
        }
        hoja.Range("A1:G1").Style.Fill.BackgroundColor = XLColor.FromHtml("#691c32");
        hoja.Range("A1:G1").Style.Font.FontColor = XLColor.White;
        hoja.Range("A1:G1").Style.Font.Bold = true;
        hoja.Range("A1:G1").Style.Alignment.WrapText = true;
        hoja.Row(1).Height = 45;
        hoja.Columns().Width = 28;
        hoja.Column(4).Width = 45;
        hoja.Column(5).Width = 40;
        hoja.Column(3).Style.DateFormat.Format = "yyyy-mm-dd";
        hoja.SheetView.FreezeRows(1);
        var diccionario = libro.AddWorksheet("Diccionario");
        diccionario.Cell(1, 1).Value = "Campo";
        diccionario.Cell(1, 2).Value = "Regla de esta entrega";
        string[] reglas = ["Corporación obligatoria. Debe corresponder al acceso elegido.", "Opcional si hay nombre. Sin IA/AI. La nomenclatura inválida requiere búsqueda por nombre en RND.", "Obligatoria. Fecha de Excel, no texto. Puede ser anterior al periodo de entrega.", "Opcional, máximo 500 caracteres.", "Opcional si hay folio; máximo 300 caracteres.", "Si falta, se obtiene del folio cuando sea posible. Debe estar dentro de su alcance.", "Opcional. Consulte la hoja Catálogos para los valores vigentes."];
        for(var i = 0; i < reglas.Length; i++)
        {
            diccionario.Cell(i + 2, 1).Value = ExcelCargaService.CampoLegible(ExcelCargaService.Encabezados[i]);
            diccionario.Cell(i + 2, 2).Value = reglas[i];
        }
        diccionario.Column(1).Width = 48;
        diccionario.Column(2).Width = 90;
        diccionario.Columns().Style.Alignment.WrapText = true;
        var referencia = libro.AddWorksheet("Catálogos");
        referencia.Cell(1, 1).Value = "Campo";
        referencia.Cell(1, 2).Value = "Valor reconocido";
        referencia.Cell(1, 3).Value = "Código";
        var filaCatalogo = 2;
        void AgregarCatalogo<T>(string campo, Dictionary<string, T> valores)
        {
            foreach(var valor in valores.OrderBy(v => v.Key))
            {
                referencia.Cell(filaCatalogo, 1).Value = campo;
                referencia.Cell(filaCatalogo, 2).Value = valor.Key;
                referencia.Cell(filaCatalogo, 3).Value = Convert.ToString(valor.Value) ?? "";
                filaCatalogo++;
            }
        }
        AgregarCatalogo("CORPORACION", catalogo.Corporaciones);
        AgregarCatalogo("ENTIDAD_DETENCION", catalogo.Entidades);
        AgregarCatalogo("TIPO_FUERO", catalogo.Fueros);
        referencia.Columns().Width = 38;
        referencia.SheetView.FreezeRows(1);
        using var memoria = new MemoryStream();
        libro.SaveAs(memoria);
        return File(memoria.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Plantilla_PrimerRespondiente.xlsx");
    }

    [Authorize(Roles = "PRIMER_RESPONDIENTE,SUPER_USUARIO")]
    [HttpPost("cargas/validacion/excel")]
    public IActionResult ExportarValidacion(ExportarValidacionRequest request)
    {
        if(request.Filas == null || request.Filas.Count == 0 || request.Filas.Count >= XLHelper.MaxRowNumber || request.Filas.Any(f => f == null))
        {
            return BadRequest(new { mensaje = "No hay resultados para exportar o exceden la capacidad de una hoja de Excel." });
        }
        return File(ExcelCargaService.ExportarResultados(request.Filas), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Resultado_validacion.xlsx");
    }

    [Authorize(Roles = "PRIMER_RESPONDIENTE,SUPER_USUARIO")]
    [HttpPost("cargas/validar")]
    public async Task<IActionResult> Validar(IFormFile archivo, [FromForm] int idPeriodo, [FromForm] string? institucion = null, [FromQuery] bool incluirCruces = true)
    {
        if(Usuario.Rol == "SUPER_USUARIO")
        {
            if(!await usuarios.InstitucionValidaAsync(institucion, "CORPORACION"))
            {
                return BadRequest(new { mensaje = "Seleccione una corporación activa para la carga." });
            }
            Usuario.Institucion = institucion;
        }
        var extension = Path.GetExtension(archivo.FileName).ToLowerInvariant();
        if(archivo.Length <= 0 || archivo.Length > limites.MaximoBytes || extension is not (".xlsx" or ".xlsm" or ".xls" or ".csv"))
        {
            return BadRequest(new { mensaje = $"Seleccione un archivo .xlsx, .xlsm, .xls o .csv de hasta {limites.MaximoBytes:N0} bytes." });
        }
        if(idPeriodo <= 0)
        {
            return BadRequest(new { mensaje = "Seleccione un periodo quincenal habilitado." });
        }
        var periodosDisponibles = await catalogos.ObtenerPeriodosAsync(Usuario);
        var periodo = periodosDisponibles.FirstOrDefault(p => p.Id == idPeriodo);
        if(periodo == null)
        {
            return BadRequest(new { mensaje = "La quincena no está disponible. Actualice los periodos." });
        }
        using var memoria = new MemoryStream();
        await archivo.CopyToAsync(memoria);
        var bytes = memoria.ToArray();
        if(extension is ".xlsx" or ".xlsm")
        {
            try
            {
                using var zip = new ZipArchive(new MemoryStream(bytes));
                if(zip.Entries.Count > limites.MaximoEntradasZip || zip.Entries.Sum(e => e.Length) > limites.MaximoDescomprimidoBytes)
                {
                    return BadRequest(new { mensaje = "El contenido descomprimido supera el límite técnico." });
                }
            }
            catch(InvalidDataException)
            {
                return BadRequest(new { mensaje = "El archivo no es un libro de Excel válido." });
            }
        }
        (List<RegistroCarga> Registros, List<ErrorFila> Errores, List<ErrorFila> Avisos) resultado;
        try
        {
            resultado = await excel.LeerAsync(bytes, Usuario, extension);
        }
        catch(ErrorFormatoCarga ex)
        {
            return BadRequest(new { mensaje = ex.Message });
        }
        catch(Exception ex) when(ex is InvalidDataException or FormatException or System.Xml.XmlException or ClosedXML.Excel.Exceptions.ClosedXMLException)
        {
            return BadRequest(new { mensaje = "El archivo está dañado, protegido o contiene valores que no se pueden leer." });
        }
        if(resultado.Errores.Count > 0)
        {
            return Ok(new { valido = false, idCarga = (Guid?)null, totalRegistros = resultado.Registros.Count, errores = resultado.Errores, avisos = resultado.Avisos });
        }
        var nombre = Path.GetFileName(archivo.FileName.Replace('\\', '/'));
        if(nombre.Length > 255)
        {
            return BadRequest(new { mensaje = "El nombre del archivo es demasiado largo." });
        }
        var (anterior, duplicados, omitidos) = await cargas.RevisarAsync(Usuario, idPeriodo, resultado.Registros);
        if(omitidos.Count > 0)
        {
            var filas = omitidos.Select(o => o.Fila).ToHashSet();
            resultado.Registros.RemoveAll(r => filas.Contains(r.Fila));
            resultado.Avisos.RemoveAll(a => filas.Contains(a.Fila));
            resultado.Avisos.AddRange(omitidos);
            if(resultado.Registros.Count == 0)
                duplicados.Add(new(0, "ENTREGA", "Todos los registros ya se entregaron. No hay datos nuevos que agregar."));
        }
        if(duplicados.Count > 0)
        {
            return Ok(new { valido = false, idCarga = (Guid?)null, totalRegistros = resultado.Registros.Count,
                errores = duplicados, avisos = resultado.Avisos });
        }
        var cruce = await rnd.CruzarAsync(resultado.Registros, periodo.Inicio, periodo.Fin);
        var registrosPorFila = resultado.Registros.ToDictionary(r => r.Fila);
        var detallePorFila = new Dictionary<int, IncidenciaValidacion>();
        IncidenciaValidacion Detalle(int fila)
        {
            if(!detallePorFila.TryGetValue(fila, out var detalle))
                detallePorFila[fila] = detalle = CruceRndService.Detallar(registrosPorFila[fila], cruce);
            return detalle;
        }
        ErrorFila ConDetalle(ErrorFila error) => registrosPorFila.ContainsKey(error.Fila)
            ? error with { Cruce = Detalle(error.Fila).Cruce } : error;
        object Respuesta(bool valido, Guid? idCarga) => new
        {
            ampliacion = anterior is { Reabierta: false } ? new { anterior.Folio, anterior.Total, omitidos = omitidos.Count } : null,
            reposicion = anterior?.Reabierta == true,
            valido, idCarga, totalRegistros = resultado.Registros.Count,
            errores = resultado.Errores.Select(ConDetalle).ToArray(),
            avisos = resultado.Avisos.Select(ConDetalle).ToArray(),
            metodos = cruce.Metodos, enlaces = cruce.Enlaces(fila => fila),
            cruces = incluirCruces ? resultado.Registros.Select(r => Detalle(r.Fila)).ToArray() : null
        };
        foreach(var administrativa in cruce.Administrativas)
        {
            resultado.Errores.Add(new(administrativa.Key, "Faltas administrativas",
                $"Se localizó en la carga diaria de faltas administrativas. No es posible reportar esta detención en eficiencia ministerial.",
                registrosPorFila[administrativa.Key].NombreDetenido,
                Detalle(administrativa.Key).Cruce));
        }
        if(resultado.Errores.Count > 0)
        {
            return Ok(Respuesta(false, null));
        }
        foreach(var registro in resultado.Registros)
        {
            var coincidencias = cruce.Filas.GetValueOrDefault(registro.Fila) ?? [];
            if(cruce.FoliosFueraDePeriodo.Contains(registro.Fila))
                resultado.Avisos.Add(new(registro.Fila, "FOLIO_RND", "La fecha del folio está fuera del periodo de entrega. El folio también se buscó en RND.", registro.FolioRnd));
            if(cruce.Revisiones.TryGetValue(registro.Fila, out var motivoRevision))
            {
                resultado.Avisos.Add(new(registro.Fila, "RND", motivoRevision, registro.FolioRnd));
                continue;
            }
            if(coincidencias.Count == 0)
            {
                var aviso = cruce.NombresConOtraFecha.Contains(registro.Fila)
                    ? "El nombre coincide en faltas administrativas con otra fecha de detención. El registro queda pendiente; requiere consentimiento y no se enviará a fiscalías."
                    : "No localizado por folio ni nombre del primer respondiente. Requiere consentimiento; no se enviará a fiscalías.";
                resultado.Avisos.Add(new(registro.Fila, "RND", aviso, registro.FolioRnd));
            }
            if(coincidencias.Count > 0 && cruce.NombresConOtraFecha.Contains(registro.Fila))
            {
                resultado.Avisos.Add(new(registro.Fila, "RND", "Localizado por nombre. La fecha de RND difiere de la informada o no está disponible.", registro.FolioRnd));
            }
            if(coincidencias.Select(c => (c.IdDetenido, c.IdDetencion)).Distinct().Count() > 1)
            {
                resultado.Avisos.Add(new(registro.Fila, "RND", "El RND tiene varias personas o detenciones para este registro; se conservan las coincidencias para seguimiento.", registro.FolioRnd));
            }
        }
        var id = await cargas.GuardarAsync(Usuario, nombre, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), idPeriodo, resultado.Registros, cruce, anterior);
        return Ok(Respuesta(true, id));
    }

    [Authorize(Roles = "PRIMER_RESPONDIENTE,SUPER_USUARIO")]
    [HttpPost("cargas/confirmar")]
    public async Task<IActionResult> Confirmar(ConfirmarCargaRequest request)
    {
        var resultado = await cargas.ConfirmarAsync(Usuario, request.IdCarga, request.AceptaNoLocalizados, request.AceptaAgregar);
        if(resultado.Mensaje != null)
        {
            return Conflict(new { codigo = "VALIDACION_ENTREGA", mensaje = resultado.Mensaje, errores = resultado.Errores ?? [] });
        }
        return resultado.Carga == null ? NotFound() : Ok(resultado.Carga);
    }

    [HttpGet("cargas/{id:guid}/previo-excel")]
    public async Task<IActionResult> PrevioExcel(Guid id)
    {
        Response.Headers.CacheControl = "no-store";
        var filas = await cargas.PrevioAsync(Usuario, id);
        if(filas.Count == 0) return NotFound();
        if(filas.Count > XLHelper.MaxRowNumber - 2) return BadRequest(new { mensaje="La quincena supera el límite de Excel." });
        return File(PrevioCargaExcel.Crear(filas), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"PREVIO_PrimerRespondiente_RND_{filas[0].Inicio:dd-MM-yyyy}_al_{filas[0].Fin:dd-MM-yyyy}.xlsx");
    }

    [HttpPost("cargas/{id:guid}/descartar")]
    public async Task<IActionResult> Descartar(Guid id) =>
        await cargas.DescartarAsync(Usuario, id) ? NoContent() : NotFound();

    [HttpGet("cargas")]
    public async Task<IActionResult> Listar() => Ok(await cargas.ListarAsync(Usuario));

    [HttpGet("cargas/{id:guid}")]
    public async Task<IActionResult> Detalle(Guid id)
    {
        var carga = await cargas.ObtenerAsync(Usuario, id);
        return carga == null ? NotFound() : Ok(carga);
    }

    [HttpGet("cargas/{id:guid}/archivo")]
    public async Task<IActionResult> Archivo(Guid id)
    {
        var carga = await cargas.ObtenerAsync(Usuario, id);
        if(carga == null)
        {
            return NotFound();
        }
        return File(ExcelCargaService.GenerarArchivo(await cargas.RegistrosAsync(Usuario, id)), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", AcuseCargaService.NombreArchivo(carga, "Detenciones", "xlsx"));
    }

    [HttpGet("cargas/{id:guid}/acuse")]
    public async Task<IActionResult> Acuse(Guid id, [FromServices] EficienciaMinisterialAPI.Data.SqlConnectionFactory factory)
    {
        var datos = await cargas.ObtenerParaAcuseAsync(Usuario, id);
        if(datos == null)
        {
            return NotFound();
        }
        var carga = datos.Carga;
        Response.Headers.CacheControl = "no-store";
        if(carga.Estado == "CONFIRMADA")
        {
            var consolidado = await HistorialController.ObtenerAcuseAsync(factory, Usuario, id.ToString(), false);
            if(consolidado.Count > 0)
                return File(AcuseCargaService.CrearPorPeriodo(consolidado), "application/pdf",
                    $"Acuse_{consolidado[0].Inicio:yyyy-MM-dd}_al_{consolidado[0].Fin:yyyy-MM-dd}.pdf");
        }
        return File(AcuseCargaService.Crear(carga, datos.Usuario, datos.Entidades, datos.Localizados), "application/pdf", AcuseCargaService.NombreArchivo(carga, "Acuse", "pdf"));
    }
}
