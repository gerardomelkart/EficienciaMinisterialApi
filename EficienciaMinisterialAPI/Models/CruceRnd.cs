namespace EficienciaMinisterialAPI.Models;

public sealed record CoincidenciaRnd(string Folio, string IdDetenido, string IdDetencion,
    string? IdPuesta, string NombrePr, string NombreMp, DateTime? FechaDetencion,
    string Entidad, string Fiscalia, string Fuero, string Metodo = "", string? Municipio = null, string? Autoridad = null, string? Motivo = null, string? Tipo = null)
{
    public string? Edad { get; init; }
    public DateTime? FechaNacimiento { get; init; }
    public string? Sexo { get; init; }
    public string? Nacionalidad { get; init; }
    public string? Delito { get; init; }
    public string[] Instituciones { get; init; } = Array.Empty<string>();
}
public sealed record ResultadoCruceRnd(string Tabla, DateTime FechaFuente,
    Dictionary<int, List<CoincidenciaRnd>> Filas)
{
    public Dictionary<int, List<CoincidenciaRnd>> Administrativas { get; init; } = [];
    public HashSet<int> NombresConOtraFecha { get; init; } = [];
    public string? TablaFa { get; init; }
}
