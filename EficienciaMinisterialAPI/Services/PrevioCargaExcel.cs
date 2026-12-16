using System.Text.Json;
using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public static class PrevioCargaExcel
{
    public static byte[] Crear(IReadOnlyList<FilaPrevio> filas)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("PREVIO - Detenciones");
        string[] columnas = ["Origen", "Fila", "Corporación", "Folio informado", "Fecha de detención", "Autoridad de puesta",
            "Nombre informado", "Entidad", "Fuero", "Estado del cruce", "Fecha de fuente", "Método", "Folio RND",
            "ID detenido", "ID detención", "Nombre RND", "Fecha RND", "Entidad RND", "Municipio", "Fuero RND",
            "ID puesta", "Autoridad RND", "Motivo", "Tipo de detención"];
        var primera = filas[0];
        var titulo = hoja.Range(1,1,1,9).Merge();
        titulo.FirstCell().Value = $"PREVIO · {primera.Inicio:dd/MM/yyyy} al {primera.Fin:dd/MM/yyyy} · {filas.Count:N0} registros · Sin valor de acuse";
        hoja.Range(1,10,1,columnas.Length).Merge().FirstCell().Value = "Resultado del cruce con el Registro Nacional de Detenciones";
        hoja.Cell(2,1).InsertData(new[] { columnas });
        hoja.Cell(3,1).InsertData(filas.Select(Valores));
        hoja.Range(1,1,2,9).Style.Fill.BackgroundColor = XLColor.FromHtml("#691C32");
        hoja.Range(1,10,2,columnas.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#22594D");
        var encabezado = hoja.Range(1,1,2,columnas.Length);
        encabezado.Style.Font.Bold = true;
        encabezado.Style.Font.FontColor = XLColor.White;
        encabezado.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        hoja.Rows(1,2).Height = 26;
        hoja.Columns(1,columnas.Length).Width = 25;
        foreach(var i in new[] { 4, 6, 7, 13, 16, 22, 23 }) hoja.Column(i).Width = 38;
        foreach(var i in new[] { 5, 11 }) hoja.Column(i).Style.DateFormat.Format = "dd/mm/yyyy";
        hoja.Range(3,12,filas.Count+2,columnas.Length).Style.Alignment.WrapText = true;
        hoja.Range(2,1,filas.Count+2,columnas.Length).SetAutoFilter();
        hoja.SheetView.FreezeRows(2);
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }

    private static object?[] Valores(FilaPrevio fila)
    {
        var cruces = JsonSerializer.Deserialize<List<CoincidenciaRnd>>(fila.Coincidencias ?? "[]") ?? [];
        string Campo(Func<CoincidenciaRnd,string?> valor) => string.Join("\n", cruces.Select(valor));
        return [fila.Origen, fila.Fila, fila.Corporacion, fila.Folio, fila.Fecha, fila.Autoridad, fila.Nombre,
            fila.Entidad, fila.Fuero, fila.Estado, fila.Fuente, Campo(c=>c.Metodo), Campo(c=>c.Folio),
            Campo(c=>c.IdDetenido), Campo(c=>c.IdDetencion), Campo(c=>c.NombrePr), Campo(c=>c.FechaDetencion?.ToString("dd/MM/yyyy")),
            Campo(c=>c.Entidad), Campo(c=>c.Municipio), Campo(c=>c.Fuero), Campo(c=>c.IdPuesta),
            Campo(c=>c.Autoridad), Campo(c=>c.Motivo), Campo(c=>c.Tipo)];
    }
}
