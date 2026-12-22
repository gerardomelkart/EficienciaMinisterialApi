namespace EficienciaMinisterialAPI.Models;

public sealed record ConfiguracionHistorica(bool Habilitada, int LimiteFilas, long Version);

public sealed record OrigenHistorico(string Corporacion, string Folio, string FechaOriginal,
    DateTime? Fecha, string Autoridad, string Nombre, string Entidad, string Fuero, Guid? Corrige, string Motivo = "", string Origen = "");

public sealed class FilaHistorica(int fila, OrigenHistorico original, byte[] huella)
{
    public int Fila { get; } = fila;
    public Guid Referencia { get; } = Guid.NewGuid();
    public OrigenHistorico Original { get; } = original;
    public byte[] Huella { get; } = huella;
    public PeriodoInfo? Periodo { get; set; }
    public string? Institucion { get; init; }
    public RegistroCarga? Registro { get; set; }
    public string Resultado { get; set; } = "INTEGRADA";
    public string Detalle { get; set; } = "";
    public string? Fuente { get; set; }
    public string? FuenteFa { get; set; }
    public DateTime? FechaFuente { get; set; }
    public DateTime? Consultado { get; set; }
    public string? EstadoCruce { get; set; }
    public CoincidenciaRnd? Coincidencia { get; set; }
    public string? FolioBase { get; set; }
    public Guid? Corrige { get; set; } = original.Corrige;

    public List<(string Campo,string Valor)> Campos { get; } = [];
    public string Categoria => Resultado == "INTEGRADA"
        ? EstadoCruce == "LOCALIZADO" ? "Localizadas en RND" : "Pendientes RND"
        : Resultado switch
        {
            "INCOMPLETA" => "Datos insuficientes",
            "DUPLICADA" => "Duplicadas",
            "EXCLUIDA" => "Faltas administrativas",
            _ => Resultado
        };
    public string Ajustes { get; private set; } = "";
    public void Anotar(string texto)
    {
        Ajustes = Ajustes.Length == 0 ? texto : $"{Ajustes} {texto}";
    }

    public bool TieneAviso => Resultado != "INTEGRADA" || EstadoCruce != "LOCALIZADO" || Detalle.Length > 0;

    public void Marcar(string resultado, string detalle)
    {
        Resultado = resultado;
        Detalle = Detalle.Length == 0 ? detalle : $"{Detalle} {detalle}";
    }
}

public sealed record EntregaHistorica(Guid Id, string Institucion, DateTime Inicio, string Folio, int Total,
    bool Reabierta, int UltimaFila, DateTime? Consulta);

public sealed record PrevioHistorico(Guid Id, int Usuario, long Version, string Archivo, string Hash,
    List<FilaHistorica> Filas, List<EntregaHistorica> Entregas, int LotesAnteriores = 0, long Numero = 0);

public sealed record ResumenHistorico(string? Corporacion, int? Anio, int Total, int Localizados,
    int PendientesRnd, int Incompletos, int Duplicados, int Excluidos)
{
    public static ResumenHistorico Contar(IEnumerable<FilaHistorica> filas, string? corporacion = null, int? anio = null)
    {
        int total = 0, localizados = 0, pendientes = 0, incompletos = 0, duplicados = 0, excluidos = 0;
        foreach(var f in filas)
        {
            total++;
            switch(f.Resultado)
            {
                case "DUPLICADA": duplicados++; break;
                case "EXCLUIDA": excluidos++; break;
                case "INCOMPLETA": incompletos++; break;
                case "INTEGRADA" when f.EstadoCruce == "LOCALIZADO": localizados++; break;
                case "INTEGRADA": pendientes++; break;
            }
        }
        return new(corporacion, anio, total, localizados, pendientes, incompletos, duplicados, excluidos);
    }
}
