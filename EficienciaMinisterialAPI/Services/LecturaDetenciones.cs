using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Microsoft.VisualBasic.FileIO;
using ExcelDataReader;
using OpenMcdf;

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
        lector.SetDelimiters(texto.AsSpan().TrimStart().StartsWith("Corporación;") || texto.AsSpan().TrimStart().StartsWith("\"Corporación\";") || texto.AsSpan().TrimStart().StartsWith("CORPORACION;") || texto.AsSpan().TrimStart().StartsWith("\"CORPORACION\";") ? ";" : ",");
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
            using var contenedor = RootStorage.Open(stream, StorageModeFlags.LeaveOpen | StorageModeFlags.StrictValidation);
            using var datos = contenedor.TryOpenStream("Workbook", out var principal) ? principal : contenedor.OpenStream("Book");
            if(datos.Length > stream.Length) throw new InvalidDataException();
            using var binario = new MemoryStream();
            datos.CopyTo(binario);
            binario.Position = 0;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            using var origen = ExcelReaderFactory.CreateBinaryReader(binario, new ExcelReaderConfiguration
            {
                SinglePassMode = true
            });
            var indice = -1;
            do
            {
                indice++;
                if(!origen.Read() || origen.FieldCount == 0 || !ExcelCargaService.EsEncabezado(origen.GetValue(0)?.ToString()?.Trim(), 0)) continue;
                VerificarFormulas(datos, indice);
                var hoja = libro.AddWorksheet("DETENCIONES");
                var fila = 0;
                do
                {
                    fila++;
                    for(var i = 0; i < Math.Min(origen.FieldCount, Columnas); i++)
                    {
                        if(origen.GetCellError(i) != null) throw new ErrorFormatoCarga($"Fila {fila}, columna {i + 1}. Celda con error.");
                        if(origen.IsDBNull(i)) continue;
                        if(fila > maximo + 1) throw new ErrorFormatoCarga($"Máximo de {maximo:N0} registros por archivo.");
                        var destino = hoja.Cell(fila, i + 1);
                        destino.Value = origen.GetValue(i) switch
                        {
                            DateTime fecha => fecha,
                            double numero => numero,
                            int entero => entero,
                            string texto => texto,
                            _ => throw new ErrorFormatoCarga($"Fila {fila}, columna {i + 1}. Tipo de celda no válido.")
                        };
                    }
                } while(origen.Read());
                break;
            } while(origen.NextResult());
            return libro;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException)
        {
            libro.Dispose();
            if(ex is ErrorFormatoCarga) throw;
            throw new InvalidDataException("No se pudo leer el archivo XLS.", ex);
        }
    }

    // ExcelDataReader entrega el valor calculado. Revisar los registros BIFF de la hoja
    // seleccionada permite distinguir una fórmula de un valor capturado.
    private static void VerificarFormulas(Stream datos, int indice)
    {
        datos.Position = 0;
        using var lector = new BinaryReader(datos, Encoding.UTF8, leaveOpen: true);
        var enHoja = false;
        while(datos.Position + 4 <= datos.Length)
        {
            var tipo = lector.ReadUInt16();
            var longitud = lector.ReadUInt16();
            var siguiente = datos.Position + longitud;
            if(siguiente > datos.Length) throw new InvalidDataException();
            if(!enHoja && tipo == 0x0085 && indice-- == 0) // BOUNDSHEET
            {
                if(longitud < 4) throw new InvalidDataException();
                datos.Position = lector.ReadUInt32();
                enHoja = true;
                continue;
            }
            if(enHoja && tipo == 0x000A) return; // EOF
            if(enHoja && tipo is 0x0006 or 0x0206 or 0x0406) // FORMULA
            {
                if(longitud < 4) throw new InvalidDataException();
                var fila = lector.ReadUInt16() + 1;
                var columna = lector.ReadUInt16() + 1;
                if(columna <= Columnas) throw new ErrorFormatoCarga($"Fila {fila}, columna {columna}. Use valores, no fórmulas.");
            }
            datos.Position = siguiente;
        }
        throw new InvalidDataException("No se pudo verificar la hoja XLS.");
    }
}
