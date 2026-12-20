using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

public sealed record SolicitudRnd(RegistroCarga Registro, string Original, string Corregido, string Nombre, DateTime DesdeNombre = default, bool SoloFolio = false, bool RecuperarEntidad = false);
public sealed record CandidatoRnd(string Folio, string Nombre, DateTime? Fecha, byte Entidad, DateTime Insercion = default);
public sealed record EnlaceRnd(string Folio, string Metodo, bool OtraFecha);

public sealed class AsignacionRnd(IReadOnlyList<SolicitudRnd> solicitudes, CriteriosCruceRnd reglas)
{
    public Dictionary<int, EnlaceRnd> Localizados { get; } = [];
    public Dictionary<int, string> Revisiones { get; } = [];
    public HashSet<int> EntidadesSinConfirmar { get; } = [];
    public HashSet<int> AvisosFa { get; } = [];
    public IEnumerable<SolicitudRnd> Pendientes => solicitudes.Where(s => !s.SoloFolio && !Localizados.ContainsKey(s.Registro.Fila)
        && !Revisiones.ContainsKey(s.Registro.Fila) && !EntidadesSinConfirmar.Contains(s.Registro.Fila) && s.Nombre.Length > 0);

    private readonly Dictionary<string, HashSet<(string Nombre, DateTime Fecha, byte Entidad)>> ocupados = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> enRevision = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ReglasCruceRnd.Claves> claves = new(StringComparer.Ordinal);
    private sealed record Eleccion(SolicitudRnd Fila, CandidatoRnd Candidato, int Distancia, int Dias);

    private static (string, DateTime, byte) Identidad(SolicitudRnd s) => (s.Nombre, s.Registro.FechaDetencion.Date, s.Registro.Entidad);

    public void Reservar(string folio, string nombre, DateTime fecha, byte entidad)
    {
        if(!ocupados.TryGetValue(folio, out var identidades))
            ocupados[folio] = identidades = [];
        identidades.Add((nombre, fecha.Date, entidad));
    }

    public void PorFolio(IReadOnlySet<string> encontrados)
    {
        foreach(var s in solicitudes)
        {
            bool original = encontrados.Contains(s.Original);
            if(!original && !encontrados.Contains(s.Corregido)) continue;
            var folio = original ? s.Original : s.Corregido;
            bool corregido = !original || (s.Registro.FolioRndOriginal != null
                && ExcelCargaService.Normalizar(s.Registro.FolioRndOriginal) != s.Original);
            Localizados.Add(s.Registro.Fila, new(folio, corregido ? ReglasCruceRnd.FolioCorregido : ReglasCruceRnd.Folio, false));
            Reservar(folio, s.Nombre, s.Registro.FechaDetencion, s.Registro.Entidad);
        }
    }

    public void PorNombreExacto(IEnumerable<CandidatoRnd> candidatos, bool administrativas)
        => PorNombreExacto([this], candidatos, administrativas);

    public static void PorNombreExacto(IEnumerable<AsignacionRnd> grupos, IEnumerable<CandidatoRnd> candidatos, bool administrativas)
    {
        var indice = candidatos.ToLookup(c => c.Nombre);
        foreach(var grupo in grupos) grupo.BuscarExactos(indice, administrativas);
    }

    private void BuscarExactos(ILookup<string, CandidatoRnd> indice, bool administrativas)
    {
        Aplicar(ReglasCruceRnd.Exacto, s =>
        {
            var porNombre = indice[s.Nombre].Where(c => c.Insercion >= s.DesdeNombre);
            if(s.RecuperarEntidad)
            {
                if(administrativas) return [];
                var exactos = porNombre.Where(c => c.Fecha?.Date == s.Registro.FechaDetencion.Date)
                    .DistinctBy(c => (c.Folio,c.Entidad)).Take(2).ToArray();
                if(exactos.Length == 1 && exactos[0].Entidad != 0)
                    return [new Eleccion(s,exactos[0],0,0)];
                Revisiones[s.Registro.Fila] = exactos.Length > 1
                    ? "Hay varias detenciones con el mismo nombre y fecha. Se requiere la entidad."
                    : "Sin coincidencia exacta de nombre y fecha con entidad identificable.";
                return [];
            }
            var opciones = porNombre.Where(c => c.Entidad == s.Registro.Entidad && c.Entidad != 0)
                .Select(c => new Eleccion(s, c, 0, Dias(s, c))).ToArray();
            if(!administrativas)
            {
                if(opciones.Length == 0 && porNombre.Any())
                    EntidadesSinConfirmar.Add(s.Registro.Fila);
                return opciones;
            }
            var mismaFecha = opciones.Where(e => e.Dias == 0).ToArray();
            if(mismaFecha.Length == 0 && opciones.Any(e => e.Candidato.Fecha.HasValue)) AvisosFa.Add(s.Registro.Fila);
            return mismaFecha;
        });
    }

    public void PorSimilitud(IEnumerable<CandidatoRnd> candidatos)
        => PorSimilitud([this], candidatos);

    public static void PorSimilitud(IEnumerable<AsignacionRnd> grupos, IEnumerable<CandidatoRnd> candidatos,
        CancellationToken cancelacion = default)
    {
        var bloques = candidatos.Where(c => c.Fecha.HasValue).ToLookup(c =>
            (c.Entidad, c.Fecha!.Value.Year, c.Fecha.Value.Month));
        foreach(var grupo in grupos)
        {
            cancelacion.ThrowIfCancellationRequested();
            grupo.BuscarSimilares(bloques, cancelacion);
        }
    }

    private void BuscarSimilares(ILookup<(byte, int, int), CandidatoRnd> bloques, CancellationToken cancelacion)
    {
        IEnumerable<Eleccion> Comparar(SolicitudRnd s, bool fonetica)
        {
            cancelacion.ThrowIfCancellationRequested();
            var fecha = s.Registro.FechaDetencion;
            foreach(var c in bloques[(s.Registro.Entidad, fecha.Year, fecha.Month)])
            {
                if(c.Insercion < s.DesdeNombre) continue;
                var dias = Dias(s, c);
                if(dias > reglas.DiasDetencion) continue;
                int? d;
                if(fonetica)
                    d = ReglasCruceRnd.CompararFonetica(Clave(s.Nombre), Clave(c.Nombre), reglas);
                else
                {
                    int distancia = ReglasCruceRnd.Distancia(s.Nombre, c.Nombre, reglas.DistanciaNombre);
                    d = distancia <= reglas.DistanciaNombre ? distancia : null;
                }
                if(d.HasValue) yield return new(s, c, d.Value, dias);
            }
        }
        Aplicar(ReglasCruceRnd.Aproximado, s => Comparar(s, false));
        Aplicar(ReglasCruceRnd.Fonetico, s => Comparar(s, true));
    }

    private ReglasCruceRnd.Claves Clave(string nombre)
    {
        if(!claves.TryGetValue(nombre, out var valor)) claves[nombre] = valor = new(nombre);
        return valor;
    }

    private static int Dias(SolicitudRnd s, CandidatoRnd c) => c.Fecha.HasValue
        ? Math.Abs((s.Registro.FechaDetencion.Date - c.Fecha.Value.Date).Days) : int.MaxValue;

    private void Aplicar(string metodo, Func<SolicitudRnd, IEnumerable<Eleccion>> opciones)
    {
        var elegidos = new List<Eleccion>();
        var disputados = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in Pendientes.ToList())
        {
            Eleccion? mejor = null;
            HashSet<string>? empatados = null;
            foreach(var e in opciones(s))
            {
                int orden = mejor == null ? -1 : (e.Distancia, e.Dias).CompareTo((mejor.Distancia, mejor.Dias));
                if(orden < 0)
                {
                    mejor = e;
                    empatados = null;
                }
                else if(orden == 0 && !StringComparer.OrdinalIgnoreCase.Equals(mejor!.Candidato.Folio, e.Candidato.Folio))
                {
                    empatados ??= new(StringComparer.OrdinalIgnoreCase) { mejor.Candidato.Folio };
                    empatados.Add(e.Candidato.Folio);
                }
            }
            if(empatados != null)
            {
                disputados.UnionWith(empatados);
                Revisiones[s.Registro.Fila] = $"Por revisar ({metodo}). Hay varios folios con la misma coincidencia. Verifica el folio de la detención.";
            }
            else if(mejor != null)
            {
                // Excluir los folios ocupados antes de comparar promovería al segundo candidato al reintentar los pendientes.
                var folio = mejor.Candidato.Folio;
                if(enRevision.Contains(folio) || (ocupados.TryGetValue(folio, out var previos) && !previos.Contains(Identidad(s))))
                    Revisiones[s.Registro.Fila] = $"Por revisar ({metodo}). El mejor folio ya está asignado a otra detención o en revisión. Verifica el folio informado.";
                else
                    elegidos.Add(mejor);
            }
        }
        // Resolver toda la etapa antes de reservar evita que el orden del Excel decida el ganador.
        foreach(var grupo in elegidos.GroupBy(e => e.Candidato.Folio, StringComparer.OrdinalIgnoreCase))
        {
            var minimo = grupo.Min(e => (e.Distancia, e.Dias));
            var identidades = grupo.Where(e => (e.Distancia, e.Dias) == minimo).Select(e => Identidad(e.Fila)).Distinct().ToArray();
            if(identidades.Length != 1) disputados.Add(grupo.Key);
            foreach(var e in grupo)
            {
                var s = e.Fila;
                if(identidades.Length != 1 || identidades[0] != Identidad(s))
                {
                    Revisiones[s.Registro.Fila] = $"Por revisar ({metodo}). El mismo folio es candidato para distintas detenciones reportadas.";
                    continue;
                }
                Localizados[s.Registro.Fila] = new(grupo.Key, metodo, e.Dias != 0);
                Reservar(grupo.Key, s.Nombre, s.Registro.FechaDetencion, s.Registro.Entidad);
            }
        }
        enRevision.UnionWith(disputados);
    }
}
