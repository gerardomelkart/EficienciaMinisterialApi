using System.Globalization;
using System.Text.RegularExpressions;

namespace EficienciaMinisterialAPI.Services;

public sealed class CriteriosCruceRnd
{
    public DateTime DesdeRnd { get; init; }
    public DateTime InicioHistorico { get; init; }
    public DateTime DesdeNombre(DateTime inicioEntrega, DateTime detencion)
    {
        var inicio = detencion.Date < inicioEntrega.Date ? InicioHistorico : inicioEntrega.Date;
        var desde = inicio.AddDays(-DiasAnticipacion);
        return desde < DesdeRnd ? DesdeRnd : desde;
    }
    public int DiasAnticipacion { get; init; }
    public int DiasDetencion { get; init; }
    public int LetrasMinimas { get; init; }
    public int DistanciaNombre { get; init; }
    public int DistanciaFonetica { get; init; }
    public int PorcentajeDistancia { get; init; }
    public int PorcentajePalabras { get; init; }
    public int DistanciaPalabra { get; init; }
    public int DistanciaContenido { get; init; }
}

public static class ReglasCruceRnd
{
    public const string Folio = "Folio";
    public const string FolioCorregido = "Folio corregido";
    public const string Exacto = "Nombre exacto";
    public const string Aproximado = "Nombre aproximado";
    public const string Fonetico = "Nombre fonético";

    public static string Nombre(string dato)
    {
        var normal = ExcelCargaService.Normalizar(dato);
        return Regex.Replace(Regex.Replace(normal, "[^A-Z0-9 ]", ""), " +", " ").Trim();
    }

    public static bool EsFaltaAdministrativa(string folio)
    {
        var partes = Regex.Replace(folio.ToUpperInvariant(), "[^A-Z0-9/]", "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        return partes.Length >= 2 && partes[1] is "IA" or "AI";
    }

    public static string CorregirFolio(string original, DateTime fechaReportada, DateTime inicio, DateTime fin,
        IReadOnlyDictionary<string, string>? equivalencias, out bool fueraDePeriodo)
    {
        fueraDePeriodo = false;
        var partes = Regex.Replace(original.ToUpperInvariant(), "[^A-Z0-9/]", "")
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if(partes.Length < 5 || partes[0].Length != 2 || !partes[0].All(char.IsAsciiLetter)
            || partes[1] is not ("FC" or "FF" or "IA" or "AI")) return "";
        var municipio = Numerar(partes[2], 3);
        var consecutivo = Numerar(partes[^1], 4);
        var textoFecha = string.Concat(partes[3..^1]);
        if(municipio == null || consecutivo == null || textoFecha.Length != 8 || !textoFecha.All(char.IsAsciiDigit))
            return "";
        var legible = DateTime.TryParseExact(textoFecha, "ddMMyyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fecha);
        fueraDePeriodo = legible && (fecha < inicio || fecha > fin);
        if(!legible || fueraDePeriodo)
        {
            var reportada = fechaReportada.ToString("ddMMyyyy", CultureInfo.InvariantCulture);
            bool fechaCorroborada = !legible || textoFecha[..4] == reportada[..4];
            if(fechaCorroborada && fechaReportada >= inicio && fechaReportada <= fin
                && textoFecha.Zip(reportada).Count(p => p.First != p.Second) == 1)
                textoFecha = reportada;
            else if(!legible) return "";
        }
        var entidad = equivalencias?.GetValueOrDefault(partes[0]) ?? partes[0];
        var fuero = partes[1] == "IA" ? "AI" : partes[1];
        return $"{entidad}/{fuero}/{municipio}/{textoFecha}/{consecutivo}";
    }

    private static string? Numerar(string valor, int longitud)
    {
        if(!valor.All(char.IsAsciiDigit)) return null;
        var significativos = valor.TrimStart('0');
        return significativos.Length <= longitud ? significativos.PadLeft(longitud, '0') : null;
    }

    public sealed class Claves(string nombre)
    {
        public string A { get; } = NormalizarFonetica(nombre);
        public string B { get; } = NormalizarFonetica(Regex.Replace(nombre, @"\bY(?=[AEIOU])", "J"));
        public string[] PalabrasA => palabrasA ??= A.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        public string[] PalabrasB => palabrasB ??= B.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        private string[]? palabrasA;
        private string[]? palabrasB;
    }

    private static string NormalizarFonetica(string nombre)
    {
        var clave = Regex.Replace(nombre, "[^A-Z ]", "").Replace("CH", "X");
        clave = Regex.Replace(clave, "G(?=[EI])", "J")
            .Replace("QU", "K").Replace("LL", "Y").Replace("PH", "F")
            .Replace('W', 'V').Replace('Z', 'S').Replace('V', 'B');
        clave = Regex.Replace(clave, "C(?=[EI])", "S")
            .Replace('C', 'K').Replace("H", "").Replace('X', 'J');
        return Regex.Replace(clave, @"([A-Z])\1+", "$1").Trim();
    }

    // Distancia OSA acotada. Sólo se calculan las diagonales alcanzables con el umbral.
    public static int Distancia(string a, string b, int limite)
    {
        var fuera = limite + 1;
        if(Math.Abs(a.Length - b.Length) > limite) return fuera;
        if(a == b) return 0;
        int n = b.Length + 1;
        Span<int> espacio = n <= 512 ? stackalloc int[3 * n] : new int[3 * n];
        var anterior = espacio[..n];
        var actual = espacio.Slice(n, n);
        var dosAtras = espacio[(2 * n)..];
        for(int j = 0; j < n; j++) anterior[j] = j;
        for(int i = 1; i <= a.Length; i++)
        {
            int desde = Math.Max(1, i - limite), hasta = Math.Min(b.Length, i + limite);
            actual[0] = i;
            if(desde > 1) actual[desde - 1] = fuera;
            for(int j = desde; j <= hasta; j++)
            {
                int cambio = anterior[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1);
                actual[j] = Math.Min(cambio, Math.Min(actual[j - 1], anterior[j]) + 1);
                if(i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                    actual[j] = Math.Min(actual[j], dosAtras[j - 2] + 1);
            }
            if(hasta + 1 < n) actual[hasta + 1] = fuera;
            var libre = dosAtras;
            dosAtras = anterior;
            anterior = actual;
            actual = libre;
        }
        return Math.Min(anterior[b.Length], fuera);
    }

    public static int? CompararFonetica(Claves a, Claves b, CriteriosCruceRnd reglas)
    {
        if(a.A.Length == 0 || b.A.Length == 0) return null;
        int limite = Math.Max(reglas.DistanciaFonetica, reglas.DistanciaContenido);
        int d = Distancia(a.A, b.A, limite);
        if(a.B != a.A) d = Math.Min(d, Distancia(a.B, b.A, limite));
        if(b.B != b.A)
        {
            d = Math.Min(d, Distancia(a.A, b.B, limite));
            if(a.B != a.A) d = Math.Min(d, Distancia(a.B, b.B, limite));
        }
        if(d <= reglas.DistanciaFonetica && 100 * d <= reglas.PorcentajeDistancia * a.A.Length) return d;
        if(d > reglas.DistanciaContenido) return null;
        bool Contenidas(string[] x, string[] y) => x.Length > 0 && 100 * x.Count(p =>
            y.Any(q => Distancia(p, q, reglas.DistanciaPalabra) <= reglas.DistanciaPalabra)) >= reglas.PorcentajePalabras * x.Length;
        if(Contenidas(a.PalabrasA, b.PalabrasA) || Contenidas(b.PalabrasA, a.PalabrasA)
            || a.B != a.A && Contenidas(a.PalabrasB, b.PalabrasA)) return d;
        return null;
    }
}
