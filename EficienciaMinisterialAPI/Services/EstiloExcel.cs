using ClosedXML.Excel;

namespace EficienciaMinisterialAPI.Services;

internal static class EstiloExcel
{
    internal static readonly XLColor Guinda = XLColor.FromHtml("#691C32");
    internal static readonly XLColor Verde = XLColor.FromHtml("#22594D");
    internal static readonly XLColor Dorado = XLColor.FromHtml("#785C36");
    internal static readonly XLColor Control = XLColor.FromHtml("#454545");
    internal static readonly XLColor Captura = XLColor.FromHtml("#EAF3EC");
    internal static readonly XLColor Borde = XLColor.FromHtml("#ABC1B4");
    internal static readonly XLColor Bloqueado = XLColor.FromHtml("#E9EDF1");

    internal static void Encabezado(IXLWorksheet hoja, int columnas, double alto = 24)
    {
        Banda(hoja.Range(1, 1, 1, columnas), Guinda);
        hoja.Row(1).Height = alto;
        hoja.SheetView.FreezeRows(1);
    }

    internal static void Banda(IXLRange rango, XLColor color)
    {
        var estilo = rango.Style;
        estilo.Fill.BackgroundColor = color;
        estilo.Font.FontColor = XLColor.White;
        estilo.Font.Bold = true;
        estilo.Alignment.Vertical = XLAlignmentVerticalValues.Center;
    }

    internal static void Tabla(IXLRange rango)
    {
        rango.CreateTable().Theme = XLTableTheme.None;
    }
}
