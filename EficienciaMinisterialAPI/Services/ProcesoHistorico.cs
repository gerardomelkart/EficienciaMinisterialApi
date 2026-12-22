using System.Threading.Channels;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;

namespace EficienciaMinisterialAPI.Services;

public sealed record EstadoHistorico(Guid Id, string Archivo, string Estado, string Mensaje, int Procesadas = 0,
    int Total = 0, ResumenHistorico? Resumen = null, ResumenHistorico[]? Grupos = null, int Nuevas = 0, int Ampliaciones = 0);

// Un único histórico en memoria por instancia. El navegador puede desconectarse
// durante el cruce; sólo la confirmación expresa persiste el lote y sus registros.
public sealed class ProcesoHistorico(IServiceScopeFactory scopes, ILogger<ProcesoHistorico> logger) : BackgroundService
{
    private sealed class Trabajo(int usuario, ConfiguracionHistorica config, string nombre)
    {
        public readonly int Usuario = usuario;
        public readonly ConfiguracionHistorica Config = config;
        public readonly CancellationTokenSource Cancelacion = new();
        public EstadoHistorico Estado = new(Guid.NewGuid(),nombre,"PROCESANDO","Leyendo la plantilla");
        public PrevioHistorico? Previo;
        public DateTime Vence = DateTime.MaxValue;
    }

    private readonly object puerta = new();
    private readonly Channel<(Trabajo Trabajo, byte[] Archivo)> cola = Channel.CreateBounded<(Trabajo,byte[])>(1);
    private Trabajo? actual;

    private static DateTime LimiteInactividad => DateTime.UtcNow.AddMinutes(15);

    private void Limpiar(long version)
    {
        if(actual == null || actual.Estado.Estado == "CONFIRMANDO") return;
        if(actual.Config.Version >= version && DateTime.UtcNow < actual.Vence) return;
        actual.Cancelacion.Cancel();
        actual = null;
    }

    public EstadoHistorico? Consultar(int usuario, long version)
    {
        lock(puerta)
        {
            Limpiar(version);
            if(actual == null) return null;
            if(actual.Usuario == usuario) return actual.Estado;
            return actual.Estado.Estado is "ERROR" or "CONFIRMADO" ? null :
                new(Guid.Empty,"","OCUPADO","Otro superusuario está revisando un histórico.");
        }
    }

    public EstadoHistorico Iniciar(int usuario, ConfiguracionHistorica config, string nombre, byte[] archivo)
    {
        lock(puerta)
        {
            Limpiar(config.Version);
            if(!config.Habilitada || actual != null && actual.Estado.Estado is not ("ERROR" or "CONFIRMADO"))
                throw new ConflictoHistorico("La carga no está disponible. Revise el trabajo en curso.");
            var trabajo = new Trabajo(usuario,config,nombre);
            if(!cola.Writer.TryWrite((trabajo,archivo)))
                throw new ConflictoHistorico("Espere a que se detenga la lectura anterior.");
            actual = trabajo;
            return trabajo.Estado;
        }
    }

    public bool Descartar(int usuario, Guid id)
    {
        lock(puerta)
        {
            if(actual == null || actual.Usuario != usuario || actual.Estado.Id != id || actual.Estado.Estado == "CONFIRMANDO")
                return false;
            actual.Cancelacion.Cancel();
            actual = null;
            return true;
        }
    }

    public PrevioHistorico? Obtener(int usuario, Guid id, long version, bool confirmar)
    {
        lock(puerta)
        {
            Limpiar(version);
            if(actual == null || actual.Usuario != usuario || actual.Estado.Id != id || actual.Estado.Estado != "PREVIO")
                return null;
            actual.Vence = LimiteInactividad;
            if(confirmar) actual.Estado = actual.Estado with { Estado = "CONFIRMANDO", Mensaje = "Guardando el histórico" };
            return actual.Previo;
        }
    }

    public void Terminar(Guid id, bool confirmado)
    {
        lock(puerta)
        {
            if(actual?.Estado.Id != id) return;
            actual.Vence = LimiteInactividad;
            if(confirmado) actual.Previo = null;
            actual.Estado = actual.Estado with
            {
                Estado = confirmado ? "CONFIRMADO" : "PREVIO",
                Mensaje = confirmado ? "Histórico confirmado" : "Revise el previo antes de confirmar"
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            using var espera = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            espera.CancelAfter(TimeSpan.FromMinutes(1));
            try
            {
                var siguiente = await cola.Reader.ReadAsync(espera.Token);
                await EjecutarAsync(siguiente.Trabajo,siguiente.Archivo,stoppingToken);
            }
            catch(OperationCanceledException) when(!stoppingToken.IsCancellationRequested)
            {
                lock(puerta) { if(actual != null) Limpiar(actual.Config.Version); }
            }
        }
    }

    private async Task EjecutarAsync(Trabajo t, byte[] archivo, CancellationToken detener)
    {
        void Avance(int procesadas, int total, string mensaje)
        {
            lock(puerta) t.Estado = t.Estado with { Procesadas=procesadas, Total=total, Mensaje=mensaje };
        }
        using var cancelacion = CancellationTokenSource.CreateLinkedTokenSource(detener,t.Cancelacion.Token);
        try
        {
            cancelacion.Token.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var servicio = scope.ServiceProvider.GetRequiredService<CargaHistoricaService>();
            var previo = await servicio.PrepararAsync(t.Estado.Id,t.Usuario,t.Config,t.Estado.Archivo,archivo,Avance,cancelacion.Token);
            var resumen = ResumenHistorico.Contar(previo.Filas);
            var grupos = previo.Filas.GroupBy(f => (f.Institucion,Anio:f.Periodo?.Inicio.Year))
                .OrderBy(g => g.Key.Anio).ThenBy(g => g.Key.Institucion)
                .Select(g => ResumenHistorico.Contar(g,g.Key.Institucion,g.Key.Anio)).ToArray();
            var entregas = previo.Filas.Where(f => f.Resultado == "INTEGRADA")
                .DistinctBy(f => (f.Institucion,f.Periodo!.Id)).ToList();
            int nuevas = entregas.Count(f => f.FolioBase == null);
            lock(puerta)
            {
                t.Previo = previo;
                t.Estado = new(t.Estado.Id,t.Estado.Archivo,"PREVIO","Revise el previo antes de confirmar",
                    resumen.Total,resumen.Total,resumen,grupos,nuevas,entregas.Count-nuevas);
                t.Vence = LimiteInactividad;
            }
            logger.LogInformation("Previo histórico {Id}: {Total} filas, {Nuevas} entregas nuevas, {Ampliadas} ampliaciones",
                previo.Id,resumen.Total,nuevas,entregas.Count-nuevas);
        }
        catch(OperationCanceledException) when(cancelacion.IsCancellationRequested) { }
        catch(Exception ex)
        {
            var mensaje = ex switch
            {
                ErrorFormatoCarga or ConflictoHistorico => ex.Message,
                InvalidDataException or System.Xml.XmlException or ClosedXML.Excel.Exceptions.ClosedXMLException =>
                    "No se pudo leer el libro de Excel. Revise el archivo y la plantilla.",
                _ => "No se pudo completar la validación o el cruce. No se guardó la carga. Revise las fuentes e intente de nuevo."
            };
            if(ex is Microsoft.Data.SqlClient.SqlException sql)
            {
                foreach(Microsoft.Data.SqlClient.SqlError error in sql.Errors)
                    logger.LogError("Histórico {Id} SQL {Numero}, estado {Estado}, clase {Clase}, línea {Linea}",
                        t.Estado.Id,error.Number,error.State,error.Class,error.LineNumber);
            }
            logger.LogError("Falló la validación histórica {Id} en {Etapa}: {Tipo}",t.Estado.Id,t.Estado.Mensaje,ex.GetType().Name);
            lock(puerta)
            {
                t.Estado = t.Estado with { Estado = "ERROR", Mensaje = mensaje };
                t.Vence = DateTime.UtcNow.AddHours(1);
            }
        }
    }
}
