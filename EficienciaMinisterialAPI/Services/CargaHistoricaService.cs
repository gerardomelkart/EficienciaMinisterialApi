using System.Security.Cryptography;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;

namespace EficienciaMinisterialAPI.Services;

public sealed class CargaHistoricaService(HistoricoRepository historico, CatalogoRepository catalogos,
    CruceRndService rnd, LimitesCarga limites)
{
    public async Task<PrevioHistorico> PrepararAsync(Guid id, int usuario, ConfiguracionHistorica config,
        string nombre, byte[] archivo, Action<int,int,string> avance, CancellationToken cancelacion)
    {
        var hash = Convert.ToHexString(SHA256.HashData(archivo));
        var (sinDato,hoy,lotesAnteriores,numero,origenes,equivalencias) = await historico.ReglasAsync(hash);
        var opciones = await catalogos.ObtenerCapturaAsync();
        var periodos = await catalogos.ObtenerPeriodosAsync(new UsuarioInfo { Id = usuario, Rol = "SUPER_USUARIO" });
        var filas = HistoricoExcel.Leer(archivo,limites,config.LimiteFilas,opciones,periodos,sinDato,hoy,cancelacion,opciones.Prefijos,equivalencias,origenes);
        var entidades = ExcelCargaService.NormalizarCatalogo(opciones.Entidades);
        var calendario = periodos.ToDictionary(p => p.Inicio.Date);
        // Resolver primero para revisar duplicados y reaperturas en la quincena definitiva.
        var faltantes = filas.Where(f => f.Resultado == "INCOMPLETA" && f.Registro != null &&
            (f.Periodo == null || f.Registro.Entidad == 0)).GroupBy(f => f.Periodo).ToArray();
        var consultas = faltantes.Select(g => new CruceRndService.Lote(g.Key?.Inicio ?? default,
            g.Key?.Fin ?? default,g.Select(f => f.Registro!).ToArray())).ToArray();
        var referencias = await rnd.CruzarLotesAsync(consultas,null,true,
            etapa => avance(0,filas.Count,$"Recuperando datos históricos · {etapa}"),cancelacion);
        foreach(var (grupo,referencia) in faltantes.Zip(referencias))
        {
            AplicarCruce(grupo,referencia,new IndiceHistorico());
            foreach(var fila in grupo)
                Recuperar(fila,entidades,calendario,hoy);
        }
        avance(0,filas.Count,"Revisando entregas y duplicados");
        var indice = new IndiceHistorico();
        var entregas = await historico.RevisarAsync(filas,indice);
        // Resolver una quincena completa evita elegir coincidencias diferentes al dividir un lote arbitrariamente.
        // Las consultas de filas sin requisitos operativos no deben reservar folios para las entregas.
        var grupos = filas.Where(f => f.Consultado == null && f.Registro != null && f.Resultado is "INTEGRADA" or "INCOMPLETA")
            .GroupBy(f => (Periodo: f.Registro!.Entidad == 0 ? null : f.Periodo, Incompleta: f.Resultado == "INCOMPLETA"))
            .OrderBy(g => g.Key.Periodo?.Inicio).ToList();
        int procesadas = filas.Count - grupos.Sum(g => g.Count());
        // Acotar la lectura por trimestre permite liberar los candidatos de similitud entre consultas.
        foreach(var tramo in grupos.GroupBy(g => g.Key.Periodo is { } p ? (p.Inicio.Year, (p.Inicio.Month - 1) / 3) : default))
        {
            cancelacion.ThrowIfCancellationRequested();
            if((await historico.ConfiguracionAsync()).Version != config.Version)
                throw new ConflictoHistorico("Cambió el permiso para la carga histórica.");
            var quincenas = tramo.ToArray();
            var lotes = quincenas.Select(g => new CruceRndService.Lote(g.Key.Periodo?.Inicio ?? default,
                g.Key.Periodo?.Fin ?? default, g.Select(f => f.Registro!).ToArray())).ToArray();
            var rango = lotes[0].Inicio == default ? "Sin fecha o entidad válida"
                : $"{lotes[0].Inicio:dd/MM/yyyy} al {lotes[^1].Fin:dd/MM/yyyy}";
            var cruces = await rnd.CruzarLotesAsync(lotes, null, true,
                etapa => avance(procesadas, filas.Count, $"{etapa} · {rango}"), cancelacion);
            foreach(var (grupo, cruce) in quincenas.Zip(cruces))
            {
                AplicarCruce(grupo, cruce, indice);
                procesadas += grupo.Count();
            }
        }
        cancelacion.ThrowIfCancellationRequested();
        var fueros = ExcelCargaService.NormalizarCatalogo(opciones.Fueros);
        foreach(var f in filas.Where(f => f.Registro?.TipoFuero == "" && f.Resultado == "INTEGRADA"))
        {
            var clave = ExcelCargaService.Normalizar(f.Original.Fuero);
            var alias = equivalencias.GetValueOrDefault(clave);
            var valor = ExcelCargaService.Normalizar(f.Coincidencia?.Fuero ?? "");
            var codigo = fueros.GetValueOrDefault(valor) ?? fueros.GetValueOrDefault($"FUERO {valor}");
            var elegido = codigo ?? alias ?? "";
            f.Registro = f.Registro! with { TipoFuero = elegido };
            if(codigo != null) f.Anotar($"Fuero obtenido del RND ({codigo}).");
            else if(alias != null) f.Anotar($"Fuero por equivalencia ({alias}).");
            if(alias != null && codigo != null && alias != codigo)
            {
                f.Campos.Add((ExcelCargaService.Encabezados[6],f.Original.Fuero));
                f.Marcar(f.Resultado,$"El fuero informado ({alias}) difiere del RND ({codigo}). Verifique el fuero.");
            }
            else if(clave.Length > 0 && elegido.Length == 0)
            {
                f.Campos.Add((ExcelCargaService.Encabezados[6],f.Original.Fuero));
                f.Marcar(f.Resultado,"Fuero sin identificar. Se guarda vacío.");
            }
        }
        return new(id,usuario,config.Version,nombre,hash,filas,entregas,lotesAnteriores,numero);
    }

    private static void Recuperar(FilaHistorica f, Dictionary<string,byte> entidades,
        Dictionary<DateTime,PeriodoInfo> calendario, DateTime hoy)
    {
        if(f.Resultado != "INCOMPLETA" || f.EstadoCruce != "LOCALIZADO" || f.Coincidencia is not { } c ||
            f.Registro is not { } r || f.Institucion == null || f.Campos.Any(x =>
                x.Campo != ExcelCargaService.Encabezados[2] && x.Campo != ExcelCargaService.Encabezados[5])) return;

        var dia = r.FechaDetencion;
        var periodo = f.Periodo;
        if(periodo == null)
        {
            if(c.Metodo != ReglasCruceRnd.Folio || c.FechaDetencion is not DateTime fecha || fecha.Date > hoy ||
                (f.Original.Fecha is DateTime original && original.Year > 1900 && original <= hoy)) return;
            dia = fecha.Date;
            if(!calendario.TryGetValue(new DateTime(dia.Year,dia.Month,dia.Day <= 15 ? 1 : 16),out periodo)) return;
        }
        byte entidad = r.Entidad;
        if(entidad == 0)
        {
            if(!string.IsNullOrWhiteSpace(f.Original.Entidad) ||
                !entidades.TryGetValue(ExcelCargaService.Normalizar(c.Entidad ?? ""),out entidad) || entidad == 0) return;
            if(c.Metodo != ReglasCruceRnd.Folio && (c.Metodo != ReglasCruceRnd.Exacto ||
                ReglasCruceRnd.Nombre(c.NombrePr) != ReglasCruceRnd.Nombre(r.NombreDetenido))) return;
        }
        f.Detalle = "";
        f.Campos.Clear();
        f.Resultado = "INTEGRADA";
        if(f.Periodo == null) f.Anotar($"Fecha obtenida del RND ({dia:dd/MM/yyyy}).");
        if(r.Entidad == 0) f.Anotar($"Entidad obtenida del RND ({c.Entidad}).");
        f.Periodo = periodo;
        f.Registro = r with { FechaDetencion = dia, Entidad = entidad };
        f.Consultado = null;
        f.Coincidencia = null;
        f.FuenteFa = null;
        f.EstadoCruce = null;
    }

    private static void AplicarCruce(IEnumerable<FilaHistorica> grupo, ResultadoCruceRnd cruce, IndiceHistorico indice)
    {
        var instante = DateTime.UtcNow;
        foreach(var f in grupo)
        {
            f.Fuente = cruce.Tabla;
            f.FechaFuente = cruce.FechaFuente;
            f.Consultado = instante;
            f.EstadoCruce = cruce.Estado(f.Fila);
            f.Coincidencia = cruce.Filas.GetValueOrDefault(f.Fila)?.Single();
            if(f.Coincidencia == null) f.FuenteFa = cruce.TablaFa;
            if(cruce.Administrativas.TryGetValue(f.Fila,out var fa))
            {
                f.Coincidencia = fa.Single();
                f.EstadoCruce = "RND_FA";
                f.Marcar("EXCLUIDA","Localizada en faltas administrativas. No se integra a las entregas.");
            }
            else if(cruce.Revisiones.TryGetValue(f.Fila,out var motivo))
                f.Marcar(f.Resultado,motivo);
            else if(f.Resultado == "INTEGRADA" && f.Coincidencia is { } c &&
                indice.Localizado(f.Institucion!,c.IdDetenido,c.IdDetencion,$"fila {f.Fila}") is string previa)
                f.Marcar("DUPLICADA",$"La misma persona y detención ya se identificaron en {previa}.");
            if(cruce.FoliosFueraDePeriodo.Contains(f.Fila))
                f.Marcar(f.Resultado,"El folio señala otra quincena.");
            if(cruce.NombresConOtraFecha.Contains(f.Fila))
                f.Marcar(f.Resultado,"El nombre coincide con otra fecha.");
        }
    }
}
