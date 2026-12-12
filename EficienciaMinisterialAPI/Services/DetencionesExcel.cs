using System.Globalization;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public static class DetencionesExcel
{
    private static readonly string[] Columnas =
    [
        "Corporación", "Folio RND sin modificar", "Fecha", "Autoridad donde se hizo la puesta",
        "Nombre", "Entidad detencion", "Tipo de fuero", "Delito detención", "Periodo del archivo",
        "Folio RND", "Folio válido nombre", "Categoría localización", "Localizado", "ID Detenido",
        "ID Detención", "Fecha detención", "Edad", "Fecha de nacimiento", "Sexo", "Nacionalidad",
        "Nombre fuero", "Descripción detención", "Entidad", "Municipio", "Delito", "Delito limpio",
        "Motivo detención limpio", "Puesta a disposición", "Nombre RND", "Nombre fiscalía",
        "Guardia Nacional", "Marina", "Otras", "Policía de Investigación Estatal", "Policía Estatal",
        "Policía Federal Ministerial", "Policía Municipal", "SEDENA", "SSPC",
        "Duplicado base ORI", "Adscripción", ""
    ];

    public sealed class Registro
    {
        public string Corporacion { get; set; } = "";
        public string FolioActual { get; set; } = "";
        public string FolioOriginal { get; set; } = "";
        public DateTime Fecha { get; set; }
        public string? Autoridad { get; set; }
        public string? Nombre { get; set; }
        public string? Entidad { get; set; }
        public string? Fuero { get; set; }
        public DateTime Inicio { get; set; }
        public DateTime Fin { get; set; }
        public string? Estado { get; set; }
        public string? Coincidencias { get; set; }
    }

    public static IEnumerable<object?[]> Proyectar(IReadOnlyList<Registro> registros, IReadOnlyList<List<CoincidenciaRnd>> cruces)
    {
        var cultura = CultureInfo.GetCultureInfo("es-MX");
        for(var i = 0; i < registros.Count; i++)
        {
            var r = registros[i];
            var grupos = cruces[i].GroupBy(c => (c.Folio, c.IdDetenido, c.IdDetencion, c.IdPuesta, c.Delito));
            foreach(var grupo in grupos.DefaultIfEmpty())
            {
                var c = grupo?.First();
                var porNombre = c?.Metodo.StartsWith("Nombre", StringComparison.OrdinalIgnoreCase) == true;
                var categoria = c == null ? (r.Estado == "POR_REVISAR" ? "Por revisar" : "No localizado")
                    : c.Metodo == ReglasCruceRnd.FolioCorregido ? "Localizado por folio corregido"
                    : porNombre ? "Localizado por " + (c.Metodo.StartsWith("Nombre PR", StringComparison.OrdinalIgnoreCase) ? "nombre" : c.Metodo.ToLowerInvariant())
                    : ExcelCargaService.Normalizar(r.FolioOriginal) != ExcelCargaService.Normalizar(r.FolioActual)
                        ? "Localizado por folio corregido" : "Localizado por folio";
                ReglasCruceRnd.CorregirFolio(r.FolioActual, r.Fecha, r.Inicio, r.Fin, null, out var fueraDePeriodo);
                if(fueraDePeriodo) categoria += " (fecha del folio fuera de rango)";
                var marcas = new int[9];
                if(grupo != null)
                {
                    foreach(var institucion in grupo.SelectMany(cruce => cruce.Instituciones))
                        Marcar(marcas, institucion);
                }
                var limpio = Limpiar(c?.Delito);
                yield return
                [
                    r.Corporacion, r.FolioOriginal, r.Fecha, r.Autoridad, r.Nombre, r.Entidad, r.Fuero, null,
                    r.Inicio.ToString("dd", cultura) + " al " + r.Fin.ToString("dd MMMM yyyy", cultura),
                    c?.Folio, porNombre ? c?.Folio : null, categoria, c == null ? "no" : "si",
                    c?.IdDetenido, c?.IdDetencion, c?.FechaDetencion,
                    int.TryParse(c?.Edad, out var edad) ? edad : null, c?.FechaNacimiento,
                    c?.Sexo, c?.Nacionalidad, c?.Fuero, c?.Tipo, c?.Entidad, c?.Municipio, c?.Delito,
                    string.Equals(c?.Delito, limpio, StringComparison.Ordinal) ? null : limpio, Limpiar(c?.Motivo),
                    c?.IdPuesta, c?.NombrePr, c?.Fiscalia,
                    marcas[0], marcas[1], marcas[2], marcas[3], marcas[4], marcas[5], marcas[6], marcas[7], marcas[8],
                    null, null, null
                ];
            }
        }
    }

    private static string? Limpiar(string? texto) => string.IsNullOrWhiteSpace(texto) ? null
        : Regex.Replace(Regex.Replace(ExcelCargaService.Normalizar(texto), @"[^\p{L}\p{Nd} ]", " "), @"\s+", " ").Trim();

    private static void Marcar(int[] marcas, string? institucion)
    {
        if(string.IsNullOrWhiteSpace(institucion)) return;
        var valor = Limpiar(institucion)!;
        var indice = valor switch
        {
            "GN" or "GUARDIA NACIONAL" => 0,
            "MARINA" or "SEMAR" or "SECRETARIA DE MARINA" => 1,
            "POLICIA DE INVESTIGACION ESTATAL" => 3,
            "POLICIA ESTATAL" => 4,
            "PFM" or "POLICIA FEDERAL MINISTERIAL" => 5,
            "POLICIA MUNICIPAL" => 6,
            "SEDENA" or "DEFENSA" or "SECRETARIA DE LA DEFENSA NACIONAL" => 7,
            "SSPC" or "SECRETARIA DE SEGURIDAD Y PROTECCION CIUDADANA" => 8,
            _ => 2
        };
        marcas[indice] = 1;
    }

    public static byte[] Crear(List<object?[]> filas)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("Detenciones");
        hoja.Cell(1, 1).InsertData(new[] { Columnas });
        if(filas.Count > 0) hoja.Cell(2, 1).InsertData(filas);
        var encabezado = hoja.Range(1, 1, 1, Columnas.Length);
        encabezado.Style.Fill.BackgroundColor = XLColor.FromHtml("#691C32");
        encabezado.Style.Font.FontColor = XLColor.White;
        encabezado.Style.Font.Bold = true;
        encabezado.Style.Alignment.WrapText = true;
        hoja.Row(1).Height = 32;
        hoja.Columns(1, Columnas.Length).Width = 23;
        foreach(var columna in new[] { 4, 5, 8, 22, 25, 26, 27, 29, 30 }) hoja.Column(columna).Width = 38;
        foreach(var columna in new[] { 3, 16, 18 }) hoja.Column(columna).Style.DateFormat.Format = "dd/mm/yyyy";
        hoja.SheetView.FreezeRows(1);
        hoja.Range(1, 1, filas.Count + 1, Columnas.Length).SetAutoFilter();
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }
}
