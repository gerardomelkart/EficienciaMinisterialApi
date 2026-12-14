using EficienciaMinisterialAPI.Repositories;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;
public sealed class UsuarioService(UsuarioRepository repository, CatalogoRepository catalogos)
{
    private static readonly string HashInexistente = BCrypt.Net.BCrypt.HashPassword(
        Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)), 12);

    public Task<UsuarioInfo?> ObtenerAsync(int id) => repository.ObtenerAsync(id);
    public Task<ResultadoEliminarUsuario> EliminarAsync(int id, int actor) => repository.EliminarAsync(id, actor);
    public Task<IEnumerable<UsuarioInfo>> ListarAsync(bool incluirInactivos = false) => repository.ListarAsync(incluirInactivos);
    public Task<ResultadoReactivarUsuario> ReactivarAsync(int id, int actor) => repository.ReactivarAsync(id, actor);

    public async Task<UsuarioInfo?> AutenticarAsync(LoginRequest request)
    {
        var usuario = await repository.ObtenerCredencialesAsync(request.Usuario.Trim());
        var hash = usuario?.PasswordHash ?? HashInexistente;
        if(!BCrypt.Net.BCrypt.Verify(request.Password, hash) || usuario == null)
        {
            return null;
        }
        var cuenta = await ObtenerAsync(usuario.Id);
        if(cuenta == null || cuenta.VersionCredenciales != usuario.VersionCredenciales) return null;
        await repository.RegistrarLoginAsync(usuario.Id);
        return cuenta;
    }

    public async Task CambiarPasswordAsync(UsuarioInfo usuario, CambiarPasswordRequest request)
    {
        if(request.PasswordNueva != request.Confirmacion || request.PasswordNueva.Length < 8
            || System.Text.Encoding.UTF8.GetByteCount(request.PasswordNueva) > 72)
        {
            throw new ArgumentException("Las contraseñas deben coincidir y tener al menos 8 caracteres y hasta 72 bytes UTF-8.");
        }
        var credenciales = await repository.ObtenerCredencialesAsync(usuario.Usuario);
        if(credenciales == null || System.Text.Encoding.UTF8.GetByteCount(request.PasswordActual) > 72
            || !BCrypt.Net.BCrypt.Verify(request.PasswordActual, credenciales.PasswordHash))
        {
            throw new ArgumentException("La contraseña actual es incorrecta.");
        }
        if(BCrypt.Net.BCrypt.Verify(request.PasswordNueva, credenciales.PasswordHash))
        {
            throw new ArgumentException("La nueva contraseña debe ser diferente de la actual.");
        }
        if(!await repository.CambiarPasswordAsync(usuario.Id, credenciales.PasswordHash, BCrypt.Net.BCrypt.HashPassword(request.PasswordNueva, 12)))
        {
            throw new ArgumentException("La cuenta cambió. Inicie sesión nuevamente.");
        }
    }

    public async Task<int> CrearAsync(CrearUsuarioRequest request, int? actor)
    {
        if(string.IsNullOrWhiteSpace(request.Usuario) || string.IsNullOrWhiteSpace(request.Nombre)
            || request.Password.Length < 8 || System.Text.Encoding.UTF8.GetByteCount(request.Password) > 72)
        {
            throw new ArgumentException("Indique nombre, usuario y contraseña de al menos 8 caracteres y hasta 72 bytes UTF-8.");
        }
        var accesos = request.Accesos ?? [new AccesoUsuario
        {
            Rol = request.Rol, Institucion = request.Institucion, Ambito = request.Ambito, Entidad = request.Entidad
        }];
        await ValidarAccesosAsync(accesos);
        return await repository.CrearAsync(request, accesos, BCrypt.Net.BCrypt.HashPassword(request.Password, 12), actor);
    }

    public async Task<bool> ActualizarAsync(int id, ActualizarUsuarioRequest request, int actor)
    {
        if(string.IsNullOrWhiteSpace(request.Usuario) || string.IsNullOrWhiteSpace(request.Nombre))
        {
            throw new ArgumentException("Indique nombre y usuario.");
        }
        await ValidarAccesosAsync(request.Accesos);
        string? hashTemporal = null;
        if(request.PasswordTemporal != null || request.Confirmacion != null)
        {
            if(id == actor)
                throw new ArgumentException("Use el cambio de contraseña personal para su propia cuenta.");
            var temporal = request.PasswordTemporal;
            if(string.IsNullOrWhiteSpace(temporal) || temporal.Length < 8 || System.Text.Encoding.UTF8.GetByteCount(temporal) > 72)
                throw new ArgumentException("La contraseña temporal debe tener al menos 8 caracteres y máximo 72 bytes UTF-8.");
            if(temporal != request.Confirmacion)
                throw new ArgumentException("Las contraseñas no coinciden.");
            hashTemporal = BCrypt.Net.BCrypt.HashPassword(temporal, 12);
        }
        return await repository.ActualizarAsync(id, request, actor, hashTemporal);
    }

    public static void ValidarEstructuraAccesos(List<AccesoUsuario> accesos, List<PerfilInfo> perfiles, List<AmbitoInfo> ambitos)
    {
        if(accesos.Count is < 1 or > 100 || accesos.Any(a => a == null))
        {
            throw new ArgumentException("Asigne entre 1 y 100 accesos válidos.");
        }
        foreach(var acceso in accesos)
        {
            if(acceso.Rol == "CONSULTA")
            {
                if(acceso.ModuloConsulta is not ("PRIMER_RESPONDIENTE" or "FISCALIA" or "AMBOS")
                    || (acceso.ModuloConsulta != "PRIMER_RESPONDIENTE" && acceso.Institucion != null))
                    throw new ArgumentException("Seleccione el módulo de consulta. Solo Primer Respondiente admite una corporación.");
            }
            else if(acceso.ModuloConsulta != null)
                throw new ArgumentException("El módulo de consulta solo aplica al perfil Consulta.");
            var perfil = perfiles.Find(p => p.Codigo == acceso.Rol);
            var ambito = ambitos.Find(a => a.Codigo == acceso.Ambito);
            if(perfil == null || ambito == null
                || (ambito.RequiereEntidad && (acceso.Entidad == null || !perfil.PermiteEstatal))
                || (!ambito.RequiereEntidad && acceso.Entidad != null)
                || (acceso.Rol == "SUPER_USUARIO" && (acceso.Ambito != "NACIONAL" || acceso.Institucion != null))
                || (perfil.RequiereInstitucion && string.IsNullOrWhiteSpace(acceso.Institucion)))
            {
                throw new ArgumentException("Perfil o alcance inválido. Asigne una institución y una entidad cuando correspondan.");
            }
        }
        if(accesos.Select(a => (a.Rol, a.ModuloConsulta, a.Institucion, a.Ambito, a.Entidad)).Distinct().Count() != accesos.Count)
        {
            throw new ArgumentException("Hay asignaciones de acceso repetidas.");
        }
    }

    private async Task ValidarAccesosAsync(List<AccesoUsuario> accesos)
    {
        // Fiscalía se asigna por territorio; no requiere institución.
        foreach(var acceso in accesos.Where(a => a.Rol == "FISCALIA")) acceso.Institucion = null;
        var opciones = await catalogos.ObtenerPerfilesAsync();
        ValidarEstructuraAccesos(accesos, opciones.Perfiles, opciones.Ambitos);
        foreach(var acceso in accesos)
        {
            acceso.Institucion = acceso.Institucion?.Trim().ToUpperInvariant();
            if(acceso.Ambito == "ESTATAL" && !await repository.EntidadValidaAsync(acceso.Entidad))
            {
                throw new ArgumentException("La entidad no está activa en el catálogo.");
            }
            var tipo = acceso.Rol == "CONSULTA" ? "CORPORACION" : opciones.Perfiles.Single(p => p.Codigo == acceso.Rol).TipoInstitucion;
            if(acceso.Institucion != null && !await repository.InstitucionValidaAsync(acceso.Institucion, tipo))
            {
                throw new ArgumentException("La institución no corresponde al perfil o no está activa.");
            }
        }
    }
}
