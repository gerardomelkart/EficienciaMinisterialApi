using System.ComponentModel.DataAnnotations;

namespace EficienciaMinisterialAPI.Models;
public sealed record LoginRequest([Required, MaxLength(80)] string Usuario, [Required, MaxLength(200)] string Password);
public sealed record CrearUsuarioRequest(
    [Required, MaxLength(80)] string Usuario,
    [Required, MaxLength(200)] string Nombre,
    [Required, MinLength(8), MaxLength(72)] string Password,
    [Required] string Rol,
    string? Institucion,
    [Required] string Ambito,
    byte? Entidad,
    List<AccesoUsuario>? Accesos = null);
public sealed record ActualizarUsuarioRequest(
    [Required, MaxLength(80)] string Usuario,
    [Required, MaxLength(200)] string Nombre,
    bool Activo,
    [Required, MinLength(1)] List<AccesoUsuario> Accesos,
    [MinLength(8), MaxLength(72)] string? PasswordTemporal = null,
    [MaxLength(72)] string? Confirmacion = null);
public sealed record CambiarPasswordRequest(
    [Required, MaxLength(200)] string PasswordActual,
    [Required, MinLength(8), MaxLength(72)] string PasswordNueva,
    [Required] string Confirmacion);
public sealed record SeleccionarAccesoRequest(int IdAcceso);
public sealed class AccesoUsuario
{
    public int Id { get; set; }
    public string Rol { get; set; } = "";
    public string? ModuloConsulta { get; set; }
    public string? Institucion { get; set; }
    public string Ambito { get; set; } = "";
    public byte? Entidad { get; set; }
}
public sealed record ConfirmarCargaRequest(Guid IdCarga, bool AceptaNoLocalizados = false, bool AceptaAgregar = false);
public sealed record ErrorFila(int Fila, string Campo, string Mensaje, string? Valor = null, string? Cruce = null);
public sealed record RegistroCarga(int Fila, string Corporacion, string FolioRnd, DateTime FechaDetencion,
                                    string AutoridadPuesta, string NombreDetenido, byte Entidad, string TipoFuero, string? FolioRndOriginal = null);
public sealed class UsuarioInfo
{
    public bool Activo { get; set; } = true;
    public bool Eliminado { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CambioPasswordPendiente { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int VersionCredenciales { get; set; }
    // La exención del superusuario solo aplica a su contraseña inicial.
    public bool DebeCambiarPassword => CambioPasswordPendiente
        && (VersionCredenciales > 0 || !Accesos.Any(a => a.Rol == "SUPER_USUARIO"));
    public int IdAcceso { get; set; }
    public List<AccesoUsuario> Accesos { get; set; } = [];

    public bool SeleccionarAcceso(int? id)
    {
        var acceso = id.HasValue ? Accesos.Find(a => a.Id == id) : Accesos.FirstOrDefault();
        if(acceso == null)
        {
            return false;
        }
        IdAcceso = acceso.Id;
        Rol = acceso.Rol;
        ModuloConsulta = acceso.ModuloConsulta;
        Institucion = acceso.Institucion;
        Ambito = acceso.Ambito;
        Entidad = acceso.Entidad;
        return true;
    }

    public int Id { get; set; }
    public string Usuario { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Rol { get; set; } = "";
    public string? ModuloConsulta { get; set; }
    public string? Institucion { get; set; }
    public string Ambito { get; set; } = "";
    public byte? Entidad { get; set; }
}
public sealed class UsuarioAutenticacion
{
    public int VersionCredenciales { get; set; }
    public int Id { get; set; }
    public string PasswordHash { get; set; } = "";
}
public sealed class CargaInfo
{
    public Guid Id { get; set; }
    public string? Folio { get; set; }
    public string Institucion { get; set; } = "";
    public string NombreArchivo { get; set; } = "";
    public DateTime PeriodoInicio { get; set; }
    public DateTime PeriodoFin { get; set; }
    public string Estado { get; set; } = "";
    public int TotalRegistros { get; set; }
    public DateTime CreadoUtc { get; set; }
    public DateTime? ConfirmadoUtc { get; set; }
}

public sealed record IncidenciaValidacion(string Tipo, int? Fila, string Campo, string Mensaje, string? Valor = null, string? Cruce = null);
public sealed record ExportarValidacionRequest(List<IncidenciaValidacion> Filas);

public sealed record RegistroDescarga(string Corporacion, string FolioRnd, DateTime FechaDetencion,
    string AutoridadPuesta, string NombreDetenido, string Entidad, string TipoFuero);

public sealed record ResultadoConfirmacionCarga(CargaInfo? Carga, string? Mensaje = null, List<ErrorFila>? Errores = null);

public sealed record ResultadoEliminarUsuario(bool Eliminado, string Mensaje, bool NoExiste = false);

public sealed record ResultadoReactivarUsuario(bool Reactivado, string Mensaje, bool NoExiste = false);

public sealed record FilaPrevio(DateTime Inicio, DateTime Fin, string Corporacion, string Origen,
    int Fila, string Folio, DateTime Fecha, string Autoridad, string Nombre, string Entidad, string Fuero,
    string Estado, DateTime? Fuente, string? Coincidencias);
