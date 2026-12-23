using System.Globalization;
using System.IO.Compression;
using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;
using ExcelDataReader;
using static EficienciaMinisterialAPI.Services.ExcelCargaService;

namespace EficienciaMinisterialAPI.Services;

internal sealed record ClaveFiscalia(string Folio, string Persona, string Detencion)
{
    public static ClaveFiscalia Crear(string folio,string persona,string detencion) =>
        new(folio.Trim().ToUpperInvariant(),persona.Trim(),detencion.Trim());
}

internal sealed record FilaFiscalia(string Archivo, int Fila, string Entidad, ClaveFiscalia Clave,
    Dictionary<string,string> Datos, string Error, string Advertencia);

internal static class HistoricoFiscaliaExcel
{
    private const string Comun = "entidad num id_key corporacion_reporta nombre_detenido_corporacion fecha_detencion_corporacion folio_rnd num_detenido num_detencion nombre_detenido fecha_detencion ";
    private const string Estatal = "municipio_detencion tipo_fuero id_puesta autoridad_puesta motivo_detencion tipo_detencion nombre_oficial_recibe recibido_por_fiscalia libertad_sede_ministerial razon_libertad audiencia_inicial legal_detencion motivo_no_legal vinculacion_proceso motivo_no_vinculacion prision_preventiva medida_cautelar masc procedimiento_abreviado inicia_juicio descripcion_conclusion comentarios";
    private const string Federal = "tipo_fuero id_puesta autoridad_puesta motivo_detencion tipo_detencion nombre_detenido_fgr recibido_por_fiscalia_fgr libertad_sede_ministerial_fgr razon_libertad_fgr audiencia_inicial_fgr control_detencion_fgr legal_detencion_fgr motivo_no_legal_fgr vinculacion_proceso_fgr motivo_no_vinculacion_fgr medida_cautelar_fgr masc_fgr masc_cumplimiento_fgr fecha_cumplimiento_masc_fgr proceso_concluido_fgr motivo_conclusion_fgr motivo_no_conclusion_fgr motivo_no_conclusion_otro_fgr comentarios_fgr";

    internal static List<FilaFiscalia> Leer(Stream archivo, string nombre, bool federal, LimitesCarga limites,
        int maximo, IReadOnlyDictionary<string,byte> entidades, CancellationToken token)
    {
        List<FilaFiscalia> filas=[];
        HashSet<byte> leidas=[];
        long disponible=limites.MaximoDescomprimidoBytes;
        if(federal) Libro(archivo,nombre);
        else
        {
            using var zip=new ZipArchive(archivo,ZipArchiveMode.Read,true);
            var archivos=zip.Entries.Where(e=>e.Name!="").ToList();
            if(zip.Entries.Count>limites.MaximoEntradasZip || archivos.Count!=32 ||
                archivos.Any(a=>!a.Name.EndsWith(".xlsx",StringComparison.OrdinalIgnoreCase)) ||
                archivos.Sum(a=>a.Length)>limites.MaximoDescomprimidoBytes)
                throw new ErrorFormatoCarga("Seleccione el ZIP estatal con los 32 libros de Excel, uno por entidad.");
            foreach(var item in archivos.OrderBy(a=>a.FullName,StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                using var entrada=item.Open();
                using var copia=new MemoryStream();
                entrada.CopyTo(copia);
                copia.Position=0;
                Libro(copia,item.Name);
            }
        }
        if(filas.Count==0) throw new ErrorFormatoCarga("No se encontraron filas con información.");
        return filas;

        void Libro(Stream flujo,string archivoOrigen)
        {
            using(var libro=new ZipArchive(flujo,ZipArchiveMode.Read,true))
            {
                disponible-=libro.Entries.Sum(e=>e.Length);
                if(disponible<0 || libro.Entries.Count>limites.MaximoEntradasZip)
                    throw new ErrorFormatoCarga("El contenido descomprimido supera el límite permitido.");
            }
            flujo.Position=0;
            using var lector=ExcelReaderFactory.CreateOpenXmlReader(flujo,new ExcelReaderConfiguration { LeaveOpen=true });
            string Celda(int i)=>i>=lector.FieldCount ? "" : lector.GetValue(i) switch
            {
                DateTime fecha=>fecha.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture),
                object valor=>Convert.ToString(valor,CultureInfo.InvariantCulture)?.Trim() ?? "",
                _=>""
            };
            var titulos=(Comun+(federal?Federal:Estatal)).Split(' ');
            if(!lector.Read() || !lector.Read() || titulos.Where((t,i)=>Normalizar(Celda(i)).Replace(' ','_')!=t.ToUpperInvariant()).Any())
                throw new ErrorFormatoCarga(federal
                    ? "Use el formato nacional de FGR del 15 de noviembre con las 19 columnas de respuesta."
                    : $"Revise la segunda fila de {archivoOrigen}. Debe conservar los encabezados del histórico estatal.");
            int numero=2;
            byte? entidadLibro=null;
            while(lector.Read())
            {
                numero++;
                token.ThrowIfCancellationRequested();
                if(numero>maximo+2 || filas.Count>=maximo) throw new ErrorFormatoCarga($"El histórico admite hasta {maximo:N0} filas.");
                if(Enumerable.Range(0,titulos.Length).All(i=>Celda(i)=="")) continue;
                var clave=ClaveFiscalia.Crear(Celda(6),Celda(7),Celda(8));
                string error="", aviso="";
                if(clave.Folio=="" || clave.Persona=="" || clave.Detencion=="")
                    error="Faltan el folio, el número de detenido o el número de detención.";
                else if(!string.Equals(Celda(2),$"{clave.Folio}|&/{clave.Persona}|&/{clave.Detencion}",StringComparison.OrdinalIgnoreCase))
                    error="La clave del archivo no coincide con el folio y los dos números de RND.";
                if(!entidades.TryGetValue(Normalizar(Celda(0)),out var entidad))
                    error="La entidad del archivo no se encontró en el catálogo.";
                else if(!federal)
                {
                    entidadLibro??=entidad;
                    if(entidadLibro!=entidad) error="El registro corresponde a otra entidad.";
                }

                var campos=federal?FiscaliaFederal.Campos:PlantillaFiscaliaService.Respuesta;
                Dictionary<string,string> datos=[];
                for(var i=0;i<campos.Length;i++)
                {
                    var valor=Celda((federal?16:18)+i);
                    if(valor=="") continue;
                    int col=i+11;
                    if(federal && col==24)
                    {
                        if(!FiscaliaFederal.Fecha(valor,out var fecha))
                        {
                            aviso="Fecha de cumplimiento MASC inválida. Se conserva la respuesta sin esa fecha.";
                            continue;
                        }
                        valor=fecha.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture);
                    }
                    else if(federal && (FiscaliaFederal.Binarias.Contains(col)||FiscaliaFederal.Listas.ContainsKey(col)))
                    {
                        var opcion=FiscaliaFederal.Opcion(col,valor);
                        if(opcion==null) error=$"Revise el valor de {campos[i].ToLowerInvariant()}.";
                        else valor=opcion;
                    }
                    else if(!federal && PlantillaFiscaliaService.Binarias.Contains(col))
                    {
                        switch(Normalizar(valor))
                        {
                            case "SI": valor="Sí"; break;
                            case "NO": valor="No"; break;
                            default:
                                var original=col switch {15=>"LEGAL ORIGINAL",17=>"VINCULACIÓN ORIGINAL",23=>"JUICIO ORIGINAL",_=>null};
                                if(original==null) error=$"Revise el valor de {campos[i].ToLowerInvariant()}.";
                                else
                                {
                                    datos[original]=valor;
                                    aviso="Se conserva el texto original en "+campos[i].ToLowerInvariant()+". Revise la respuesta.";
                                }
                                continue;
                        }
                    }
                    datos[campos[i]]=valor;
                }
                if(!federal && Celda(33).StartsWith("Revisar",StringComparison.OrdinalIgnoreCase) && aviso=="")
                    aviso="La fiscalía marcó la respuesta para revisar su consistencia con el catálogo.";
                if(!datos.ContainsKey("RECIBIDO POR FISCALÍA") && datos.Keys.Any(c=>c!="NOMBRE EN FGR"))
                    aviso="Falta indicar si se recibió. El seguimiento queda pendiente y no se guardan respuestas parciales.";
                filas.Add(new(archivoOrigen,numero,Celda(0),clave,datos,error,aviso));
            }
            if(!federal && (entidadLibro==null || !leidas.Add(entidadLibro.Value)))
                throw new ErrorFormatoCarga($"Revise {archivoOrigen}. El ZIP debe contener una sola hoja de datos por cada una de las 32 entidades.");
        }
    }

    internal static byte[] Exportar(IEnumerable<DetalleFiscalia> detalle)
    {
        using var libro=new XLWorkbook();
        var hoja=libro.AddWorksheet("Revisión");
        string[] titulos=["Archivo","Fila original","Entidad","Folio RND","Número de detenido","Número de detención","Resultado","Detalle"];
        hoja.Cell(1,1).InsertData(new[]{titulos});
        hoja.Cell(2,1).InsertData(detalle.Select(d=>new object[]{d.Archivo,d.Fila,d.Entidad,d.Folio,d.Persona,d.Detencion,d.Resultado,d.Motivo}));
        EstiloExcel.Encabezado(hoja,titulos.Length);
        hoja.RangeUsed()!.SetAutoFilter();
        hoja.Columns(1,8).Width=26;
        hoja.Column(1).Width=56;
        hoja.Column(2).Width=16;
        hoja.Column(8).Width=90;
        hoja.Column(8).Style.Alignment.WrapText=true;
        using var salida=new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }
}
