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
        var (sinDato,hoy,lotes) = await historico.ReglasAsync(hash);
        var opciones = await catalogos.ObtenerCapturaAsync();
        var periodos = await catalogos.ObtenerPeriodosAsync(new UsuarioInfo { Id = usuario, Rol = "SUPER_USUARIO" });
        var filas = HistoricoExcel.Leer(archivo,limites,config.LimiteFilas,opciones,periodos,sinDato,hoy,cancelacion);
        avance(0,filas.Count,"Revisando entregas y duplicados");
        var indice = new IndiceHistorico();
        var entregas = await historico.RevisarAsync(filas,indice);
        // Resolver una quincena completa evita elegir coincidencias diferentes al dividir un lote arbitrariamente.
        // Las consultas de filas sin requisitos operativos no deben reservar folios para las entregas.
        var grupos = filas.Where(f => f.Registro != null && f.Resultado is "INTEGRADA" or "INCOMPLETA")
            .GroupBy(f => (Periodo: f.Registro!.Entidad == 0 ? null : f.Periodo, Incompleta: f.Resultado == "INCOMPLETA"))
            .OrderBy(g => g.Key.Periodo?.Inicio).ToList();
        int procesadas = filas.Count - grupos.Sum(g => g.Count());
        foreach(var grupo in grupos)
        {
            cancelacion.ThrowIfCancellationRequested();
            if((await historico.ConfiguracionAsync()).Version != config.Version)
                throw new ConflictoHistorico("Cambió el permiso para la carga histórica.");
            var p = grupo.Key.Periodo;
            avance(procesadas,filas.Count,p == null ? "Verificando folios sin fecha o entidad válida" : $"Cruce RND del {p.Inicio:dd/MM/yyyy} al {p.Fin:dd/MM/yyyy}");
            var cruce = await rnd.CruzarAsync(grupo.Select(f => f.Registro!).ToList(),
                p?.Inicio ?? default,p?.Fin ?? default,historico:true);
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
                procesadas++;
            }
        }
        cancelacion.ThrowIfCancellationRequested();
        return new(id,usuario,config.Version,nombre,hash,filas,entregas,lotes);
    }
}
