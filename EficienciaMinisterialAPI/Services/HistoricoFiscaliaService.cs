using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using EficienciaMinisterialAPI.Data;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Repositories;
using Microsoft.Data.SqlClient;

namespace EficienciaMinisterialAPI.Services;

internal sealed record DetalleFiscalia(string Archivo,int Fila,string Entidad,string Folio,string Persona,
    string Detencion,string Resultado,string Motivo);

internal sealed record RevisionFiscalia(string Version, int Total, int Nuevas, int Pendientes, int Existentes,
    int Excluidas, int Asignaciones, int Transferencias, int Advertencias, List<DetalleFiscalia> Detalle, List<string> Folios);

public sealed class HistoricoFiscaliaService(SqlConnectionFactory factory, HistoricoRepository historico, LimitesCarga limites)
{
    private sealed record Origen(long Registro,string Folio,string Persona,string Detencion,byte Entidad,
        DateTime Inicio, DateTime Fin, bool Asignado, bool Estatal, long? Entrega);
    private sealed record Integracion(FilaFiscalia Fila, Origen Origen);

    internal async Task<RevisionFiscalia> ProcesarAsync(IFormFile archivo, int usuario, string? version,
        bool confirmar, CancellationToken token)
    {
        var config=await historico.ConfiguracionAsync();
        if(!config.Habilitada) throw new ConflictoHistorico("Se desactivó la carga histórica.");
        var extension=Path.GetExtension(archivo.FileName).ToLowerInvariant();
        if(extension is not (".xlsx" or ".zip") || archivo.Length<=0 || archivo.Length>limites.MaximoBytes)
            throw new ErrorFormatoCarga("Seleccione el ZIP estatal o el Excel nacional de la FGR dentro del límite permitido.");
        bool federal=extension==".xlsx";
        string tipo=federal?"F":"E";
        await using var db=await factory.AbrirAsync();
        var entidades=(await CatalogoRepository.EntidadesCapturaAsync(db,true))
            .GroupBy(p=>ExcelCargaService.Normalizar(p.Key)).ToDictionary(g=>g.Key,g=>g.Select(p=>p.Value).Distinct().Single());
        byte[] huella;
        List<FilaFiscalia> filas;
        try
        {
            using var flujo=archivo.OpenReadStream();
            huella=await SHA256.HashDataAsync(flujo,token);
            flujo.Position=0;
            filas=HistoricoFiscaliaExcel.Leer(flujo,Path.GetFileName(archivo.FileName),federal,limites,config.LimiteFilas,entidades,token);
        }
        catch(Exception ex) when(ex is not (ErrorFormatoCarga or OperationCanceledException or OutOfMemoryException))
        {
            throw new ErrorFormatoCarga("No se pudo leer el archivo. Verifique que conserve las hojas y encabezados originales.",ex);
        }
        await using var tx=confirmar?(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,token):null;
        if(confirmar)
        {
            var bloqueo=await db.ExecuteScalarAsync<int>("""
                DECLARE @resultado int;
                EXEC @resultado=sys.sp_getapplock @Resource='EM-FISCALIA-ACUMULADA',@LockMode='Exclusive',
                    @LockOwner='Transaction',@LockTimeout=30000;
                SELECT @resultado;
                """,transaction:tx,commandTimeout:40);
            if(bloqueo<0) throw new ConflictoHistorico("Hay otra confirmación en curso. Intente nuevamente.");
        }
        var vigente=await db.ExecuteScalarAsync<long?>("""
            SELECT CONVERT(bigint,version) FROM primer_respondiente.configuracion_historica WHERE id=1 AND habilitada=1
            """,transaction:tx);
        if(vigente!=config.Version) throw new ConflictoHistorico("Cambió el permiso de carga. Vuelva a validar.");
        var origenes=(await db.QueryAsync<Origen>(new CommandDefinition("""
            SELECT o.registro,o.folio,o.id_detenido Persona,o.id_detencion Detencion,o.entidad,
                c.periodo_inicio Inicio,c.periodo_fin Fin,
                CONVERT(bit,CASE WHEN d.tipo IS NULL THEN 0 ELSE 1 END) Asignado,
                CONVERT(bit,CASE WHEN e.tipo IS NULL THEN 0 ELSE 1 END) Estatal,s.entrega
            FROM fiscalia.origen o
            JOIN primer_respondiente.registro r ON r.id=o.registro JOIN primer_respondiente.carga c ON c.id=r.id_carga
            LEFT JOIN fiscalia.destino d ON d.folio=o.folio AND d.id_detenido=o.id_detenido AND d.id_detencion=o.id_detencion AND d.tipo=@tipo
            LEFT JOIN fiscalia.destino e ON e.folio=o.folio AND e.id_detenido=o.id_detenido AND e.id_detencion=o.id_detencion AND e.tipo='E'
            LEFT JOIN fiscalia.respuesta s ON s.registro=o.registro AND s.tipo=@tipo AND s.vigente=1;
            """,new {tipo},tx,180,cancellationToken:token))).ToDictionary(o=>ClaveFiscalia.Crear(o.Folio,o.Persona,o.Detencion));
        var repetidas=filas.GroupBy(f=>f.Clave).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        List<DetalleFiscalia> detalle=[];
        List<Integracion> nuevas=[];
        List<Origen> destinos=[];
        List<string> folios=[];
        int pendientes=0,existentes=0,excluidas=0,transferencias=0,advertencias=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(huella);
        void Agregar(string valor)=>hash.AppendData(Encoding.UTF8.GetBytes(valor));
        Agregar($"{usuario}/{config.Version}/{tipo}/");
        foreach(var fila in filas)
        {
            token.ThrowIfCancellationRequested();
            var clave=fila.Clave;
            void Anotar(string estado,string motivo)
            {
                detalle.Add(new(fila.Archivo,fila.Fila,fila.Entidad,clave.Folio,clave.Persona,clave.Detencion,estado,motivo));
                Agregar(estado);
            }
            string error=fila.Error;
            origenes.TryGetValue(clave,out var origen);
            if(error=="")
            {
                if(repetidas.Contains(clave)) error="La misma detención aparece varias veces en este histórico. Revise las filas repetidas.";
                else if(origen==null) error="No se encontró una detención confirmada con el mismo folio, número de detenido y número de detención.";
                else if(!federal && entidades[ExcelCargaService.Normalizar(fila.Entidad)]!=origen.Entidad)
                    error="La entidad difiere de la detención confirmada. Revise la entidad antes de integrar.";
            }
            if(error!="" || origen==null) { excluidas++; Anotar("Sin integrar",error); continue; }
            Agregar($"/{origen.Registro}/{origen.Entidad}/{origen.Entrega}/{origen.Asignado}/{origen.Estatal}/");
            if(origen.Entrega!=null)
            {
                existentes++;
                Anotar("Ya respondida","Se conserva la respuesta vigente de esta fiscalía.");
                continue;
            }
            if(!origen.Asignado) destinos.Add(origen);
            if(fila.Advertencia!="") advertencias++;
            if(!fila.Datos.TryGetValue("RECIBIDO POR FISCALÍA",out var recibido))
            {
                pendientes++;
                Anotar("Pendiente",fila.Advertencia!=""?fila.Advertencia:"Sin respuesta. Disponible en la plantilla de la fiscalía.");
                continue;
            }
            nuevas.Add(new(fila,origen));
            string motivo=fila.Advertencia;
            if(recibido==FiscaliaFederal.Fuero)
            {
                if(!origen.Estatal) transferencias++;
                motivo=(origen.Estatal?"Incompetencia de fuero. Se conserva el seguimiento estatal.":"Incompetencia de fuero. Se habilita el seguimiento estatal. ")+motivo;
            }
            Anotar(fila.Advertencia==""?"Nueva":"Con aviso",motivo);
        }
        var revision=Convert.ToHexString(hash.GetHashAndReset());
        if((confirmar || version!=null) && version!=revision)
            throw new ConflictoHistorico("Los datos cambiaron desde la revisión. Valide de nuevo antes de continuar.");
        if(tx!=null)
        {
            if(nuevas.Count==0 && destinos.Count==0) throw new ConflictoHistorico("No hay cambios nuevos por integrar.");
            using var tabla=new DataTable();
            foreach(var campo in new[]{"folio","id_detenido","id_detencion","tipo","origen"}) tabla.Columns.Add(campo,typeof(string));
            foreach(var o in destinos) tabla.Rows.Add(o.Folio,o.Persona,o.Detencion,tipo,"HISTORICO");
            await DatosRelacionales.CopiarAsync(db,tx,tabla,"fiscalia.destino");
            foreach(var grupo in nuevas.GroupBy(i=>federal?(byte?)null:i.Origen.Entidad))
            {
                token.ThrowIfCancellationRequested();
                var inicio=grupo.Min(i=>i.Origen.Inicio);
                var recibidos=grupo.Count(i=>i.Fila.Datos["RECIBIDO POR FISCALÍA"]=="Sí");
                var id=await db.ExecuteScalarAsync<long>("""
                    INSERT fiscalia.entrega(inicio,fin,entidad,usuario,recibidos,no_recibidos,huella,acumulada,historica)
                    OUTPUT inserted.id VALUES(@inicio,@fin,@entidad,@usuario,@recibidos,@otros,@huella,1,1);
                    """,new {inicio,fin=grupo.Max(i=>i.Origen.Fin),entidad=grupo.Key,usuario,recibidos,otros=grupo.Count()-recibidos,huella},tx);
                await PlantillaFiscaliaService.GuardarAsync(db,tx,id,tipo,grupo.ToDictionary(i=>i.Origen.Registro,i=>i.Fila.Datos));
                folios.Add($"EM-FIS-{inicio:yyyy}-{id}");
            }
            await db.ExecuteAsync("INSERT seguridad.bitacora(id_usuario,accion) VALUES(@usuario,@accion)",
                new {usuario,accion=federal?"HISTORICO_FGR":"HISTORICO_ESTATAL"},tx);
            await tx.CommitAsync(token);
        }
        return new(revision,filas.Count,nuevas.Count,pendientes,existentes,excluidas,destinos.Count,transferencias,advertencias,detalle,folios);
    }
}
