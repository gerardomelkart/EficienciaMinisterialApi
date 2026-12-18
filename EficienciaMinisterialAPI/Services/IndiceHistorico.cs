using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

// Misma corporación y día. Un folio compartido con nombres distintos no basta
// para descartar una persona. También se consulta la captura anterior a Pendientes RND.
public sealed class IndiceHistorico
{
    private readonly Dictionary<(string, DateTime, string), string> nombres = [];
    private readonly Dictionary<(string, DateTime, string), string> folios = [];
    private readonly Dictionary<(string, DateTime, string), string> sinNombre = [];
    private readonly Dictionary<(string, string, string), string> detenciones = [];

    public string? Revisar(string corporacion, DateTime fecha, string nombre, string folio, string origen)
    {
        var persona = (corporacion, fecha.Date, ExcelCargaService.Normalizar(nombre));
        var clave = (corporacion, fecha.Date, ExcelCargaService.Normalizar(folio));
        if(persona.Item3.Length > 0 && nombres.TryGetValue(persona, out var anterior)) return anterior;
        if(clave.Item3.Length > 0 && (persona.Item3.Length == 0 ? folios : sinNombre).TryGetValue(clave, out anterior))
            return anterior;
        if(persona.Item3.Length > 0) nombres.TryAdd(persona, origen);
        if(clave.Item3.Length > 0)
        {
            folios.TryAdd(clave, origen);
            if(persona.Item3.Length == 0) sinNombre.TryAdd(clave, origen);
        }
        return null;
    }

    public string? Localizado(string corporacion, string? detenido, string? detencion, string origen)
    {
        if(string.IsNullOrWhiteSpace(detenido) || string.IsNullOrWhiteSpace(detencion)) return null;
        var clave = (corporacion, detenido, detencion);
        return detenciones.TryAdd(clave, origen) ? null : detenciones[clave];
    }
}
