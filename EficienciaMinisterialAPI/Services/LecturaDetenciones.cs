using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Microsoft.VisualBasic.FileIO;
using NPOI.HSSF.UserModel;
using NPOI.SS.UserModel;

namespace EficienciaMinisterialAPI.Services;

internal sealed class ErrorFormatoCarga(string mensaje, Exception? causa = null) : FormatException(mensaje, causa);

internal static class LecturaDetenciones
{
    private static int Columnas => ExcelCargaService.Encabezados.Length;

    public static XLWorkbook DesdeCsv(byte[] bytes, int maximo)
    {
        string texto;
        try
        {
            texto = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }
        catch(DecoderFallbackException)
        {
            texto = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(bytes);
        }
        if(texto.Contains('\0')) throw new ErrorFormatoCarga("Guarde el CSV como UTF-8.");
        using var lector = new TextFieldParser(new StringReader(texto));
        lector.SetDelimiters(texto.AsSpan().TrimStart().StartsWith("CORPORACION;") || texto.AsSpan().TrimStart().StartsWith("\"CORPORACION\";") ? ";" : ",");
        var libro = new XLWorkbook();
        try
        {
            var hoja = libro.AddWorksheet("DETENCIONES");
            var fila = 0;
            while(!lector.EndOfData)
            {
                var campos = lector.ReadFields();
                if(campos == null) break;
                fila++;
                if(fila > maximo + 1) throw new ErrorFormatoCarga($"Máximo de {maximo:N0} registros por archivo.");
                if(campos.Length != Columnas)
                    throw new ErrorFormatoCarga($"Fila {fila} del CSV. Se esperan {Columnas} columnas. Encierre los campos con separadores entre comillas.");
                for(var i = 0; i < Columnas; i++)
                {
                    var valor = campos[i];
                    if(valor.Length == 0) continue;
                    if(valor.Length > 32767) throw new ErrorFormatoCarga($"Fila {fila} del CSV. El campo supera 32,767 caracteres.");
                    var celda = hoja.Cell(fila, i + 1);
                    if(fila > 1 && i == 2 && DateTime.TryParseExact(valor, ["d/M/yyyy", "yyyy-MM-dd"],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha))
                        celda.Value = fecha;
                    else
                        celda.Value = valor;
                }
            }
            return libro;
        }
        catch(MalformedLineException ex)
        {
            libro.Dispose();
            throw new ErrorFormatoCarga($"Revise las comillas del CSV en la línea {ex.LineNumber}.", ex);
        }
        catch
        {
            libro.Dispose();
            throw;
        }
    }

    public static XLWorkbook DesdeXls(Stream stream, int maximo)
    {
        var libro = new XLWorkbook();
        try
        {
            using var origen = new HSSFWorkbook(stream);
            for(var h = 0; h < origen.NumberOfSheets; h++)
            {
                var fuente = origen.GetSheetAt(h);
                if(fuente.GetRow(0)?.GetCell(0)?.ToString()?.Trim() != "CORPORACION") continue;
                var hoja = libro.AddWorksheet("DETENCIONES");
                for(var f = 0; f <= fuente.LastRowNum; f++)
                {
                    var fila = fuente.GetRow(f);
                    if(fila == null) continue;
                    for(var i = 0; i < Columnas; i++)
                    {
                        var dato = fila.GetCell(i);
                        if(dato == null || dato.CellType == CellType.Blank) continue;
                        var destino = hoja.Cell(f + 1, i + 1);
                        if(f > maximo) throw new ErrorFormatoCarga($"Máximo de {maximo:N0} registros por archivo.");
                        switch(dato.CellType)
                        {
                            case CellType.Formula:
                                throw new ErrorFormatoCarga($"Fila {f + 1}, columna {i + 1}. Use valores, no fórmulas.");
                            case CellType.Numeric:
                                destino.Value = dato.NumericCellValue + (i == 2 && origen.IsDate1904() ? 1462 : 0);
                                break;
                            case CellType.String:
                                destino.Value = dato.StringCellValue;
                                break;
                            default:
                                throw new ErrorFormatoCarga($"Fila {f + 1}, columna {i + 1}. Tipo de celda no válido.");
                        }
                    }
                }
                break;
            }
            return libro;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            libro.Dispose();
            if(ex is ErrorFormatoCarga) throw;
            throw new InvalidDataException("No se pudo leer el archivo XLS.", ex);
        }
    }
}
