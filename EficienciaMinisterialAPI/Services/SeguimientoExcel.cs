using System.Text.Json;
using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;

namespace EficienciaMinisterialAPI.Services;

internal static class SeguimientoExcel
{
    private static readonly string[] Base = ["Entidad", "Número", "Coincidencias en RND", "Corporación", "Nombre informado", "Fecha de detención informada", "Folio RND", "Número de detenido", "Número de detención", "Nombre en RND", "Fecha de detención en RND", "Municipio de detención", "Tipo de fuero", "Número de puesta a disposición", "Autoridad receptora", "Motivo de detención", "Tipo de detención", "Recibido por Fiscalía", "Libertad ministerial", "Motivo de libertad", "Audiencia inicial", "Detención legal", "Motivo de detención ilegal", "Vinculación a proceso", "Motivo de no vinculación", "Prisión preventiva", "Medida cautelar", "MASC", "Procedimiento abreviado", "Inicio de juicio", "Conclusión del proceso", "Comentarios", "Entrega de primer respondiente", "Folio RND informado", "Cruce RND", "Entrega de Fiscalía", "Método de localización RND"];

    private static readonly string[] Exclusivos = FiscaliaFederal.Campos.Except(PlantillaFiscaliaService.Respuesta).ToArray();
    private static readonly string[] Titulos = ["Nombre en FGR","Control de detención","Cumplimiento MASC",
        "Fecha de cumplimiento MASC","Proceso concluido","Motivo de no conclusión","Otro motivo de no conclusión"];
    internal static readonly string[] Columnas = [..Base[..17],"Fiscalía","Estado del seguimiento",..Base[17..],..Titulos];

    internal static string[] Proyectar(Fila r, int indice, bool incluirFiscalia)
    {
        var respuestas=!incluirFiscalia || r.Datos==null ? null : JsonSerializer.Deserialize<Dictionary<string,string>>(r.Datos);
        var cruces = JsonSerializer.Deserialize<List<CoincidenciaRnd>>(r.Coincidencias ?? "[]") ?? [];
        string Campo(Func<CoincidenciaRnd,string?> campo) => string.Join("\n", cruces.Select(campo));
        var comunes = new string[] {r.Entidad,(indice+1).ToString(),cruces.Count.ToString(),
            r.Corporacion,r.Nombre,r.Fecha.ToString("yyyy-MM-dd"),Campo(c=>c.Folio),Campo(c=>c.IdDetenido),
            Campo(c=>c.IdDetencion),Campo(c=>c.NombrePr),Campo(c=>c.FechaDetencion?.ToString("yyyy-MM-dd")),
            Campo(c=>c.Municipio),Campo(c=>c.Fuero),Campo(c=>c.IdPuesta),Campo(c=>c.Autoridad),Campo(c=>c.Motivo),Campo(c=>c.Tipo)}
            .Concat(PlantillaFiscaliaService.Respuesta.Select(c=>respuestas?.GetValueOrDefault(c) ?? ""))
            .Concat(new[]{r.Entrega,r.Folio,ExcelCargaService.EstadoLegible(r.Cruce),!incluirFiscalia ? "" : r.FolioFiscalia ?? (r.Fiscalia!=null?"Pendiente":"No aplica"),string.Join(", ", cruces.Select(c=>c.Metodo).Distinct())}).ToArray();
        if(!incluirFiscalia) return comunes;
        var autoridad=r.Fiscalia switch { "E"=>"Estatal","F"=>"Federal (FGR)",_=>"Sin asignación" };
        var estado=r.Incompetencia switch
        {
            "FUERO"=>"Incompetencia","INTERNA"=>"Incompetencia interna",
            _=>r.FolioFiscalia!=null?"Respondido":r.Fiscalia!=null?"Pendiente":"No aplica"
        };
        return [..comunes[..17],autoridad,estado,..comunes[17..],..Exclusivos.Select(c=>respuestas?.GetValueOrDefault(c) ?? "")];
    }

    internal static byte[] Crear(List<string[]> filas, bool incluirFiscalia=true)
    {
        var encabezados=incluirFiscalia?Columnas:Base;
        using var libro=new XLWorkbook();
        var hoja=libro.AddWorksheet("Seguimiento ministerial");
        hoja.Cell(2,1).InsertData(new[]{encabezados});
        if (filas.Count > 0) hoja.Cell(3,1).InsertData(filas);
        void Encabezado(int desde, int hasta, string titulo, XLColor color)
        {
            var banda = hoja.Range(1, desde, 1, hasta);
            if (desde < hasta) banda.Merge();
            banda.FirstCell().Value = titulo;
            EstiloExcel.Banda(hoja.Range(1, desde, 2, hasta), color);
        }
        Encabezado(1, 6, "Información reportada por primer respondiente", EstiloExcel.Guinda);
        Encabezado(7, 17, "Registro Nacional de Detenciones", EstiloExcel.Dorado);
        Encabezado(18, incluirFiscalia?34:32, "Seguimiento de Fiscalía", EstiloExcel.Verde);
        Encabezado(incluirFiscalia?35:33, incluirFiscalia?39:37, "Control de entregas", EstiloExcel.Control);
        if(incluirFiscalia) Encabezado(40,encabezados.Length,"Datos adicionales de FGR",EstiloExcel.Verde);
        hoja.Range(3,3, Math.Max(3, filas.Count+2),17).Style.Alignment.WrapText = true;
        hoja.Row(1).Height = 26;
        hoja.Row(2).Height = 32;
        hoja.Row(2).Style.Alignment.WrapText = true;
        hoja.SheetView.FreezeRows(2);
        hoja.Range(2, 1, filas.Count + 2, encabezados.Length).SetAutoFilter();
        hoja.Columns(1, encabezados.Length).Width = 26;
        hoja.Column(7).Width = 36;
        var diccionario = libro.AddWorksheet("Diccionario de datos");
        string[][] definiciones = [
            ["Variable", "Campo", "Tipo", "Descripción"],
            ["Entidad federativa", "Entidad", "Texto", "Nombre de la entidad federativa"],
            ["Número ", "Número", "Numérico", "Número consecutivo asignado por el CNI-SESNSP"],
            ["Coincidencias en RND", "Coincidencias en RND", "Numérico", "Cantidad de coincidencias en el Registro Nacional de Detenciones."],
            ["Corporación federal ", "Corporación", "Texto", "Corporación federal que reporta la detección:\n1.  Guardia Nacional,\n2.  Secretaría de la Defensa Nacional (SEDENA), \n3.  Secretaría de Marina (SEMAR), y\n4. Secretaría de Seguridad y Protección Ciudadana (SSPC)"],
            ["Nombre de la persona detenida", "Nombre informado", "Texto", "Nombre de la persona detenida reportada por la corporación federal"],
            ["Fecha de la detención", "Fecha de detención informada", "Fecha", "Fecha (AAAA/MM/DD) de la detención reportada por la corporación federal"],
            ["Folio del Registro Nacional de Detenciones", "Folio RND", "Numérico", "Folio asignado por el Registro Nacional de Detenciones (RND)"],
            ["Número de detenido", "Número de detenido", "Numérico", "Número de la persona detenida en el RND."],
            ["Número de la detención", "Número de detención", "Numérico", "Se refiere al número que se asignó a la detección en el RND"],
            ["Nombre del detenido", "Nombre en RND", "Texto", "Nombre de la persona detenida registrado en el RND"],
            ["Fecha de la detención", "Fecha de detención en RND", "Alfanumérico", "Fecha (AAAA/MM/DD) de la detención registrada en el RND"],
            ["Municipio de detencion", "Municipio de detención", "Texto", "Demarcación territorial donde se llevó a cabo la detención reportada en el RND"],
            ["Tipo de fuero", "Tipo de fuero", "Texto", "Se refiere al fuero competente registrado en el RND: \n1.     Fuero común  \n2.     Fuero federal"],
            ["Número único (ID) de la persona detenida a puesta a disposición", "Número de puesta a disposición", "Numérico", "Número único registrado en RND de la persona detenida a puesta a disposición"],
            ["Autoridad que tiene a su disposición la persona detenida ", "Autoridad receptora", "Texto", "Se refiere a la autoridad que recibió a la persona detenida. En caso de venir en blanco, implica que la Fiscalía/Procuraduría General de Justicia Estatal no actualizó este registro en el RND"],
            ["Motivo de la detención", "Motivo de detención", "Texto", "Motivo por el cual la persona registrada en el RND fue detenida "],
            ["Tipo de detención", "Tipo de detención", "Texto", "Se refiere a la forma de la detención: Flagrancia, Caso urgente, y  Orden de aprehensión"],
            ["¿La persona detenida fue recibida por la Fiscalía/Procuraduría General de Justicia Estatal?", "Recibido por Fiscalía", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí se encontró o no, a la persona registrada en el RND"],
            ["¿Se le otorgó la libertad ministerial a la persona detenida? ", "Libertad ministerial", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí la persona registrada en el RND se le otorgó o no la libertad ministerial"],
            ["Razón de la libertad ministerial", "Motivo de libertad", "Texto", "Detalle de los motivos por los cuales se le otorgó la libertad ministerial a la persona registrada en el RND"],
            ["¿La persona detenida fue presentada en audiencia inicial?", "Audiencia inicial", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí la persona registrada en el RND fue o no presentada en audiencia inicial"],
            ["¿Fue legal la detención?", "Detención legal", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí el juez calificó como legal o no la detención de la persona registrada en el RND"],
            ["Motivo de la detención ilegal", "Motivo de detención ilegal", "Texto", "Descripción del motivo por el cual el juez calificó que la detención de la persona registrada en el RND fue ilegal"],
            ["¿La persona detenida se vinculó a proceso?", "Vinculación a proceso", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí el juez determinó vincular o no a proceso a la persona registrada en el RND"],
            ["Motivo de la no vinculación a proceso", "Motivo de no vinculación", "Texto", "Descripción de la razón por la cual el juez determinó la no vinculación a proceso de la persona registrada en el RND"],
            ["¿El juez otorgó medida cautelar de prisión preventiva a la persona detenida?", "Prisión preventiva", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí el juez otorgó o no la prisión preventiva como medida cautelar a la persona registrada en el RND"],
            ["Medida cautela distinta a la prisión preventiva", "Medida cautelar", "Texto", "Descripción de las medidas cautelares otorgadas por el juez a la persona registrada en el RND, distintas a la prisión preventiva "],
            ["¿Se aplicó algún Mecanismo Alternativo de Solución de Controversias (MASC)?", "MASC", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí se aplicó o no algún Mecanismo Alternativo de Solución de Controversias (MASC)"],
            ["¿La persona detenida tuvo un procedimiento abreviado?  ", "Procedimiento abreviado", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí la persona registrada en el RND tuvo o no un procedimiento abreviado como parte de su proceso"],
            ["¿Se inició proceso de juicio oral?", "Inicio de juicio", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, responder sí el juicio oral se encuentra abierto o no; o bien se concluyó el proceso de juicio oral"],
            ["Motivo de la conclusión del proceso penal", "Conclusión del proceso", "Texto", "Conforme a las bases de datos internas de la Fiscalía/Procuraduría General de Justicia Estatal, describir la razón por la que se dio por concluido el proceso penal de la persona registrada en el RND. Ejemplo: MASC, Criterio de Oportunidad, Incompetencia, Sentencia, Suspención Condicional, Sobreseimiento."],
            ["Comentarios", "Comentarios", "Texto", "Comentarios adicionales o aclaraciones de la Fiscalía/Procuraduría General de Justicia Estatal a la búsqueda de la persona registrada en el RND en sus bases de datos internas."]
        ];
        if(incluirFiscalia)
            definiciones=[..definiciones,["Fiscalía","Fiscalía","Texto","Seguimiento estatal o federal de la misma detención."],
                ["Estado del seguimiento","Estado del seguimiento","Texto","La incompetencia de fuero cierra la parte federal y habilita el seguimiento estatal."],
                ..Titulos.Select(c=>new[]{c,c,c.StartsWith("Fecha")?"Fecha":"Texto","Información adicional reportada por la FGR."})];
        diccionario.Cell(1,1).InsertData(definiciones);
        EstiloExcel.Encabezado(diccionario, 4);
        diccionario.Columns(1,3).Width = 32;
        diccionario.Column(4).Width = 90;
        diccionario.RangeUsed()!.Style.Alignment.WrapText = true;
        using var salida=new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }

    internal sealed class Fila
    {
        public string Corporacion {get;set;}="";
        public string Entidad {get;set;}="";
        public string Entrega {get;set;}="";
        public string Folio {get;set;}="";
        public string Nombre {get;set;}="";
        public DateTime Fecha {get;set;}
        public string Cruce {get;set;}="";
        public string? Fiscalia {get;set;}
        public string? Incompetencia {get;set;}
        public string? FolioFiscalia {get;set;}
        public string? Coincidencias {get;set;}
        public string? Datos {get;set;}
    }
}
