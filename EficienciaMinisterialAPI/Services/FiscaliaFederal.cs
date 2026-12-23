using System.Globalization;

namespace EficienciaMinisterialAPI.Services;

internal static class FiscaliaFederal
{
    internal const string Fuero = "No, incompetencia de fuero";
    internal const string Interna = "No, incompetencia interna";
    internal const string Pendiente = "Pendiente de celebrarse";
    // Orden de las 19 respuestas del formato nacional de noviembre.
    internal static readonly string[] Campos = [
        "NOMBRE EN FGR", "RECIBIDO POR FISCALÍA", "LIBERTAD MINISTERIAL", "MOTIVO LIBERTAD",
        "AUDIENCIA INICIAL", "CONTROL DE DETENCIÓN", "DETENCIÓN LEGAL", "MOTIVO DETENCIÓN ILEGAL",
        "VINCULACIÓN A PROCESO", "MOTIVO NO VINCULACIÓN", "MEDIDA CAUTELAR", "MASC",
        "CUMPLIMIENTO MASC", "FECHA DE CUMPLIMIENTO MASC", "PROCESO CONCLUIDO",
        "SITUACIÓN O CONCLUSIÓN DEL PROCESO", "MOTIVO DE NO CONCLUSIÓN", "OTRO MOTIVO DE NO CONCLUSIÓN", "COMENTARIOS"
    ];
    internal static readonly int[] Binarias = [13,16,17,19,22,25];
    internal static readonly Dictionary<int,string[]> Listas = new()
    {
        [12]=["Sí","No",Fuero,Interna], [15]=["Sí","No",Pendiente], [23]=["Inmediato","Diferido"]
    };

    internal static string? Opcion(int col, string valor)
    {
        var clave=ExcelCargaService.Normalizar(valor);
        if(col==17 && clave is "LEGAL" or "ILEGAL") return clave=="LEGAL" ? "Sí" : "No";
        return (Listas.GetValueOrDefault(col) ?? ["Sí","No"]).FirstOrDefault(o=>ExcelCargaService.Normalizar(o)==clave);
    }

    internal static bool Fecha(string valor, out DateTime fecha) =>
        DateTime.TryParseExact(valor, ["d/M/yyyy","yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out fecha);

    internal static void Validar(Func<int,string> valor, Action<int,string> error, Dictionary<string,string> datos)
    {
        for(int col=11;col<=29;col++)
        {
            var texto=valor(col);
            if(texto=="") continue;
            if(texto=="[fórmula]") { error(col,"Capture el valor sin fórmulas."); continue; }
            if(Binarias.Contains(col) || Listas.ContainsKey(col))
            {
                var opcion=Opcion(col,texto);
                if(opcion==null) { error(col,"Elija una opción de la lista."); continue; }
                texto=opcion;
            }
            if(col==24)
            {
                if(!Fecha(texto,out var fecha)) { error(col,"Escriba una fecha válida en formato día/mes/año."); continue; }
                texto=fecha.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture);
            }
            datos[Campos[col-11]]=texto;
        }
        string? Campo(int col)=>datos.GetValueOrDefault(Campos[col-11]);
        void Requerir(int col)
        {
            if(valor(col)=="") error(col,"Complete este campo de acuerdo con la respuesta anterior.");
        }
        Requerir(12);
        if(Campo(12)!="Sí")
        {
            if(Enumerable.Range(13,16).Any(i=>valor(i)!="")) error(12,"Si no se recibió, deje vacías las etapas del proceso.");
            return;
        }
        Requerir(13);
        if(Campo(13)=="Sí") Requerir(14);
        if(Campo(13)=="No") Requerir(15);
        if(Campo(15)=="Sí") Requerir(16);
        if(Campo(16)=="Sí") Requerir(17);
        if(Campo(17)=="No") Requerir(18);
        if(Campo(19)=="No") Requerir(20);
        if(Campo(22)!="Sí" && (Campo(23)!=null || Campo(24)!=null)) error(22,"Indique si se aplicó un MASC antes de informar su cumplimiento.");
        if(Campo(25)=="Sí") Requerir(26);
        if(Campo(25)=="No" && Campo(26)!=null) error(26,"Deje el motivo de conclusión vacío si el proceso sigue abierto.");
        if(Campo(25)=="Sí" && (Campo(27)!=null || Campo(28)!=null)) error(27,"El proceso se marcó como concluido.");
        if(ExcelCargaService.Normalizar(valor(27)).StartsWith("OTRO")) Requerir(28);
    }
}
