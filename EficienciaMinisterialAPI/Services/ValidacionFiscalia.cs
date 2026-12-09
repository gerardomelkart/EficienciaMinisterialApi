using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;
using System.Text.Json;
using static EficienciaMinisterialAPI.Services.PlantillaFiscaliaService;

namespace EficienciaMinisterialAPI.Services;

public sealed record IncidenciaFiscalia(int? Fila, string Campo, string Detalle);

public sealed class ValidacionFiscalia(int esperados)
{
    internal SortedDictionary<long, Dictionary<string,string>> Respuestas { get; } = new();
    public int Omitidos { get; private set; }
    public int Esperados { get; } = esperados;
    public int Recibidos { get; private set; }
    public int NoRecibidos { get; private set; }
    public List<IncidenciaFiscalia> Errores { get; } = [];

    private static string TextoComparable(string valor) =>
        new string(ExcelCargaService.Normalizar(valor).Where(c => !char.IsPunctuation(c) && !char.IsWhiteSpace(c)).ToArray());

    private static string Fecha(DateTime valor) => valor.ToString("yyyy-MM-dd HH:mm:ss");
    private static string Clave(params string[] valores) => JsonSerializer.Serialize(valores);
    private static string ClaveOrigen(FilaInformePr r) => Clave(Fecha(r.PeriodoInicio), Fecha(r.PeriodoFin),
        r.FolioEntrega, r.Corporacion, r.FolioRnd, Fecha(r.FechaDetencion), r.NombreDetenido, r.Entidad, r.AutoridadPuesta, r.Fuero);

    public static ValidacionFiscalia Revisar(XLWorkbook libro, List<FilaInformePr> filas, List<Opcion> opciones, long revision = 0, bool acumulada = false, bool actualizaciones = false)
    {
        var resultado = new ValidacionFiscalia(acumulada ? filas.Count : filas.Count(f => !f.Atendido));
        if(revision > 0 && libro.Properties.Keywords != $"EM-FISCALIA-{revision}")
        {
            resultado.Errores.Add(new(null, "Plantilla", "La plantilla es anterior a la corrección. Descargue la plantilla vigente y complete toda la entrega."));
            return resultado;
        }
        var columnas = Origen.Concat(Respuesta).ToArray();
        if(!libro.TryGetWorksheet("Seguimiento", out var hoja)
            || (acumulada && (hoja.Cell(2, ColumnaReferencia).GetString() != "REFERENCIA"
                || hoja.Cell(2, ColumnaReferencia + 1).GetString() != "VERSIÓN"))
            || columnas.Where((titulo, i) => hoja.Cell(2, i + 1).GetString() != titulo).Any())
        {
            resultado.Errores.Add(new(null, "Plantilla", "Descargue la plantilla vigente y conserve sus encabezados."));
            return resultado;
        }
        var atendidas = filas.Where(f => !acumulada && f.Atendido).GroupBy(ClaveOrigen).ToDictionary(g => g.Key, g => g.Count());
        var pendientes = filas.Where(f => !acumulada && !f.Atendido).GroupBy(ClaveOrigen).ToDictionary(g => g.Key, g => new Queue<long>(g.Select(f => f.IdRegistro)));
        var porId = acumulada ? filas.ToDictionary(f => f.IdRegistro) : null;
        var vistas = new HashSet<long>();
        var listas = opciones.ToLookup(x => x.Grupo);
        foreach(var fila in hoja.RowsUsed(XLCellsUsedOptions.Contents).Where(r => r.RowNumber() >= 3))
        {
            string Valor(int col) => fila.Cell(col).HasFormula ? "[fórmula]" : fila.Cell(col).GetString().Trim();
            void Error(int col, string mensaje) => resultado.Errores.Add(new(fila.RowNumber(), columnas[col - 1], mensaje));
            var clave = Clave(Enumerable.Range(1, Origen.Length).Select(i => {
                var c = fila.Cell(i);
                if(c.HasFormula) return "[fórmula]";
                return i is 1 or 2 or 6 && c.DataType == XLDataType.DateTime ? Fecha(c.GetDateTime()) : c.GetString();
            }).ToArray());
            long registro;
            if(porId != null)
            {
                if(!long.TryParse(Valor(ColumnaReferencia), out registro) || !porId.TryGetValue(registro, out var origen)
                    || !vistas.Add(registro) || ClaveOrigen(origen) != clave)
                {
                    resultado.Errores.Add(new(fila.RowNumber(), "Precarga", "Fila repetida, modificada o ajena a la precarga vigente."));
                    continue;
                }
                var captura = Enumerable.Range(Origen.Length + 1, Respuesta.Length).Select(Valor).ToArray();
                if(captura.All(string.IsNullOrEmpty)) continue;
                if(Valor(ColumnaReferencia + 1) != (origen.VersionFiscalia?.ToString() ?? ""))
                {
                    Error(11, "La respuesta cambió desde la descarga. Descargue la plantilla vigente.");
                    continue;
                }
                if(origen.VersionFiscalia.HasValue)
                {
                    if(captura.SequenceEqual(ValoresPrecargados(origen))) continue;
                    if(!actualizaciones)
                    {
                        Error(11, "Las actualizaciones de respuestas precargadas están desactivadas.");
                        continue;
                    }
                }
            }
            else if(!pendientes.TryGetValue(clave, out var ids) || !ids.TryDequeue(out registro))
            {
                if (atendidas.GetValueOrDefault(clave) > 0)
                {
                    atendidas[clave]--;
                    resultado.Omitidos++;
                    continue;
                }
                resultado.Errores.Add(new(fila.RowNumber(), "Precarga", "Fila repetida, modificada o ajena a la precarga vigente."));
                continue;
            }

            string? Binaria(int col, bool obligatoria = true)
            {
                var respuesta = TextoComparable(Valor(col)) switch
                {
                    "SI" => "Sí",
                    "NO" => "No",
                    _ => null
                };
                if(respuesta == null && obligatoria) Error(col, "Seleccione Sí o No.");
                return respuesta;
            }

            var datos = new Dictionary<string,string>();
            resultado.Respuestas[registro] = datos;
            string? GuardarBinaria(int col, bool obligatoria = true)
            {
                var respuesta = Binaria(col, obligatoria);
                if(respuesta != null) datos[columnas[col - 1]] = respuesta;
                return respuesta;
            }

            void GuardarCatalogo(int col, bool obligatorio = true, bool excluirPrisionPreventiva = false)
            {
                var valor = Valor(col);
                if(valor.Length == 0)
                {
                    if(obligatorio) Error(col, col == 20 ? "Seleccione al menos una medida cautelar." : "Seleccione el motivo correspondiente.");
                    return;
                }
                var grupo = Grupos.First(g => g.Columna == col).Grupo;
                var valores = col == 20 ? valor.Split(';', StringSplitOptions.TrimEntries) : new[] { valor };
                var canonicas = new List<string>();
                foreach(var opcion in valores)
                {
                    var claveOpcion = TextoComparable(opcion);
                    var oficial = listas[grupo].FirstOrDefault(o => TextoComparable(o.Descripcion) == claveOpcion);
                    if(oficial == null) Error(col, "Use una opción del catálogo.");
                    else if(excluirPrisionPreventiva && claveOpcion == "XIVPRISIONPREVENTIVA")
                        Error(col, "Seleccione una medida cautelar distinta de prisión preventiva.");
                    else canonicas.Add(oficial.Descripcion);
                }
                datos[columnas[col - 1]] = string.Join("; ", canonicas);
            }

            // El seguimiento opcional se conserva aunque alguna etapa no aplique.
            for(var col = 21; col <= 23; col++) GuardarBinaria(col, obligatoria: false);
            for(var col = 24; col <= 25; col++)
            {
                var valor = Valor(col);
                if(valor.Length > 0) datos[columnas[col - 1]] = valor;
            }

            var recibido = GuardarBinaria(11);
            if(recibido == "No") resultado.NoRecibidos++;
            if(recibido != "Sí") continue;
            resultado.Recibidos++;

            var libertad = GuardarBinaria(12);
            if(libertad == null) continue;
            if(libertad == "Sí")
            {
                GuardarCatalogo(13);
                datos[columnas[13]] = "No";
                continue;
            }

            var audiencia = GuardarBinaria(14);
            if(audiencia == null) continue;
            if(audiencia == "No")
            {
                Error(14, "Seleccione Sí en Audiencia inicial cuando Libertad ministerial sea No.");
                continue;
            }

            var legal = GuardarBinaria(15);
            if(legal == null) continue;
            if(legal == "No")
            {
                GuardarCatalogo(16);
                continue;
            }

            var vinculacion = GuardarBinaria(17);
            if(vinculacion == null) continue;
            if(vinculacion == "No")
            {
                GuardarCatalogo(18);
                continue;
            }

            var prision = GuardarBinaria(19);
            if(prision != null) GuardarCatalogo(20, obligatorio: prision == "No", excluirPrisionPreventiva: prision == "No");
        }
        if(acumulada)
        {
            if(resultado.Respuestas.Count == 0 && resultado.Errores.Count == 0)
                resultado.Errores.Add(new(null, "Entrega", "Capture al menos una respuesta nueva o una actualización permitida."));
            return resultado;
        }
        if (resultado.Esperados == 0)
            resultado.Errores.Add(new(null, "Entrega", "No quedan registros pendientes para confirmar en esta quincena."));
        var faltantes = pendientes.Values.Sum(q => q.Count);
        if(faltantes > 0) resultado.Errores.Add(new(null, "Precarga", $"Faltan {faltantes} filas originales de la precarga vigente."));
        if(resultado.Recibidos + resultado.NoRecibidos != resultado.Esperados)
            resultado.Errores.Add(new(null, "Recibido por fiscalía", "La suma de Sí y No debe coincidir con el total precargado."));
        return resultado;
    }
}
