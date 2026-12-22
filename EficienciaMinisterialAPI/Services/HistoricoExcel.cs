using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using EficienciaMinisterialAPI.Models;
using static EficienciaMinisterialAPI.Services.ExcelCargaService;

namespace EficienciaMinisterialAPI.Services;

public static class HistoricoExcel
{
    private const string Referencia = "REFERENCIA_HISTORICA";

    public static List<FilaHistorica> Leer(byte[] archivo, LimitesCarga limites, int maximo, CatalogoCaptura catalogos,
        IEnumerable<PeriodoInfo> periodos, IReadOnlySet<string> sinDato, DateTime hoy, CancellationToken token = default,
        IReadOnlyDictionary<string,(byte Id,string Nombre)>? prefijos = null,
        IReadOnlyDictionary<string,string?>? equivalencias = null,
        IReadOnlyDictionary<string,Guid>? origenes = null)
    {
        using var entrada = new MemoryStream(archivo);
        using(var zip = new ZipArchive(entrada, ZipArchiveMode.Read, true))
        {
            if(zip.Entries.Count > limites.MaximoEntradasZip || zip.Entries.Sum(e => e.Length) > limites.MaximoDescomprimidoBytes)
                throw new ErrorFormatoCarga("El contenido del archivo supera el límite de seguridad.");
        }
        entrada.Position = 0;
        using var libro = new XLWorkbook(entrada);
        if(!libro.TryGetWorksheet("PLANTILLA", out var hoja) ||
            !Encabezados.Select((campo,i) => !hoja.Cell(1,i+1).HasFormula && EsEncabezado(hoja.Cell(1,i+1).GetString().Trim(),i)).All(v => v))
            throw new ErrorFormatoCarga("Use la hoja PLANTILLA con las siete columnas de Primer Respondiente en su orden original.");
        int ultima = hoja.LastRowUsed()?.RowNumber() ?? 1;
        if(ultima - 1 > maximo) throw new ErrorFormatoCarga($"El histórico admite hasta {maximo:N0} filas por archivo.");
        var columnas = hoja.LastColumnUsed()?.ColumnNumber() ?? 0;
        bool actual = columnas == 10 && hoja.Cell(1,8).GetString() == "Fila original"
            && hoja.Cell(1,10).GetString() == "Referencia de origen" && !hoja.Cell(1,10).HasFormula;
        if(columnas > 10 || (columnas == 10 && !actual) || (columnas >= 8 && !actual && (hoja.Cell(1,8).HasFormula || hoja.Cell(1,8).GetString().Trim() is not (Referencia or "Carga y fila de origen")))
            || (columnas >= 9 && (hoja.Cell(1,9).HasFormula || hoja.Cell(1,9).GetString().Trim() != "MOTIVO")))
            throw new ErrorFormatoCarga("Hay columnas adicionales. Use la plantilla original o la de correcciones sin modificar los encabezados.");

        var instituciones = NormalizarCatalogo(catalogos.Corporaciones);
        var entidades = NormalizarCatalogo(catalogos.Entidades);
        var fueros = NormalizarCatalogo(catalogos.Fueros);
        var calendario = periodos.ToDictionary(p => p.Inicio.Date);
        var referencias = new HashSet<Guid>();
        var filas = new List<FilaHistorica>();
        for(int i = 2; i <= ultima; i++)
        {
            token.ThrowIfCancellationRequested();
            var celdas = Enumerable.Range(1,columnas).Select(c => hoja.Cell(i,c)).ToArray();
            if(celdas.Any(c => c.HasFormula))
                throw new ErrorFormatoCarga($"Fila {i}. Sustituya las fórmulas por valores antes de importar.");
            var valores = celdas.Select(c => c.GetString()).ToArray();
            if(valores.All(string.IsNullOrWhiteSpace)) continue;
            Guid? corrige = null;
            if(columnas >= 8)
            {
                string clave = actual ? valores[9] : valores[7];
                if(actual && (!int.TryParse(valores[7],out int origen) || origen < 2 ||
                    !clave.EndsWith($" · fila {origen}",StringComparison.Ordinal)))
                    throw new ErrorFormatoCarga($"Fila {i}. Conserve la fila original de la plantilla de correcciones.");
                if((!Guid.TryParse(clave, out var referencia) &&
                    (origenes == null || !origenes.TryGetValue(clave,out referencia))) || !referencias.Add(referencia))
                    throw new ErrorFormatoCarga($"Fila {i}. Conserve la referencia de corrección sin repetirla.");
                corrige = referencia;
            }
            DateTime? fecha = LeerFecha(celdas[2], out var dia) ? dia.Date : null;
            if(fecha.HasValue) valores[2] = dia.ToString("O", CultureInfo.InvariantCulture);
            var original = new OrigenHistorico(valores[0],valores[1],valores[2],fecha,valores[3],valores[4],valores[5],valores[6],corrige);
            var huella = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001f',valores.Take(7).Select(Normalizar))));
            var institucion = instituciones.GetValueOrDefault(Normalizar(original.Corporacion));
            byte entidad = entidades.GetValueOrDefault(Normalizar(original.Entidad));
            string fuero = fueros.GetValueOrDefault(Normalizar(original.Fuero), "");
            PeriodoInfo? periodo = null;
            if(fecha is DateTime d && d <= hoy)
                periodo = calendario.GetValueOrDefault(new DateTime(d.Year, d.Month, d.Day <= 15 ? 1 : 16));

            var limpio = System.Text.RegularExpressions.Regex.Replace(original.Folio, @"\p{Cf}", "");
            string folio = Normalizar(limpio);
            string nombre = original.Nombre.Trim();
            if(sinDato.Contains(ReglasCruceRnd.Nombre(folio)) || celdas[1].DataType == XLDataType.Error) folio = "";
            if(sinDato.Contains(ReglasCruceRnd.Nombre(nombre)) || celdas[4].DataType == XLDataType.Error) nombre = "";
            string? deducida = null;
            if(string.IsNullOrWhiteSpace(original.Entidad) &&
                EntidadDeFolio(folio,fecha ?? default,prefijos ?? catalogos.Prefijos,out var codigo))
            {
                entidad = codigo.Id;
                deducida = codigo.Nombre;
            }
            bool leyenda = equivalencias != null && equivalencias.TryGetValue(Normalizar(original.Folio),out var valor) && valor == null;
            if(leyenda) folio = "";
            bool largo = (!leyenda && original.Folio.Length > 40) || folio.Length > 40 || nombre.Length > 300 || original.Autoridad.Length > 500;
            var motivos = new List<string>();
            var campos = new SortedSet<int>();
            void Avisar(int columna, string mensaje)
            {
                campos.Add(columna);
                motivos.Add(mensaje);
            }
            if(institucion == null) Avisar(0, "Revise la corporación.");
            if(fecha == null) Avisar(2, "Capture la fecha de detención como fecha de Excel.");
            else if(fecha > hoy) Avisar(2, "La fecha de detención es futura.");
            else if(periodo == null) Avisar(2, "La fecha de detención no corresponde a una quincena habilitada.");
            if(entidad == 0) Avisar(5, string.IsNullOrWhiteSpace(original.Entidad) ? "Falta la entidad de detención." : "La entidad no figura en el catálogo ni en sus equivalencias.");
            if(folio.Length == 0 && nombre.Length == 0) Avisar(1, "Falta el folio o el nombre.");
            if(folio.Length == 0 && nombre.Length == 0) campos.Add(4);
            if((!leyenda && original.Folio.Length > 40) || folio.Length > 40) Avisar(1,"El folio supera 40 caracteres.");
            if(nombre.Length > 300) Avisar(4,"El nombre supera 300 caracteres.");
            if(original.Autoridad.Length > 500) Avisar(3,"La autoridad supera 500 caracteres.");
            for(int j = 0; j < 6; j++)
                if(celdas[j].DataType == XLDataType.Error) campos.Add(j);
            if(celdas.Take(6).Any(c => c.DataType == XLDataType.Error)) motivos.Add("Hay celdas con error de Excel.");

            // Sin fecha se necesita folio. Sin entidad se puede buscar por nombre y día exactos.
            var consulta = !largo && (folio.Length > 0 || (nombre.Length > 0 && periodo != null))
                ? new RegistroCarga(i, institucion ?? "", folio, fecha.GetValueOrDefault(), original.Autoridad.Trim(),
                    nombre, entidad, fuero, leyenda ? null : original.Folio)
                : null;
            var fila = new FilaHistorica(i, original, huella)
            {
                Institucion = institucion, Periodo = periodo, Registro = consulta
            };
            foreach(int j in campos)
                fila.Campos.Add((Encabezados[j], j == 2 && fecha.HasValue ? dia.ToString("dd/MM/yyyy") : valores[j]));
            if(motivos.Count > 0) fila.Marcar("INCOMPLETA",string.Join(" ",motivos));
            if(limpio != original.Folio) fila.Anotar("Se retiraron caracteres invisibles del folio para el cruce.");
            if(leyenda) fila.Anotar("La leyenda del folio se interpreta como folio vacío.");

            if(deducida != null)
            {
                fila.Anotar($"Entidad obtenida del folio ({folio[..2]}): {deducida}.");
            }
            if(ReglasCruceRnd.EsFaltaAdministrativa(folio)) fila.Marcar("EXCLUIDA","Folio de falta administrativa.");
            filas.Add(fila);
        }
        if(filas.Count == 0) throw new ErrorFormatoCarga("La plantilla no contiene datos.");
        return filas;
    }

    public static byte[] Correcciones(IEnumerable<OrigenHistorico> filas)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("PLANTILLA");
        hoja.Cell(1,1).InsertData(new[] { Encabezados.Select(CampoLegible).Append("Fila original").Append("MOTIVO").Append("Referencia de origen").ToArray() });
        hoja.Cell(2,1).InsertData(filas.Select(f => new object?[] {f.Corporacion,f.Folio,(object?)f.Fecha ?? f.FechaOriginal,
            f.Autoridad,f.Nombre,f.Entidad,f.Fuero,int.Parse(f.Origen.Split(' ')[^1],CultureInfo.InvariantCulture),f.Motivo,f.Origen}));
        hoja.Column(3).Style.DateFormat.Format = "dd/mm/yyyy";
        hoja.Columns(1,8).Width = 32;
        hoja.Columns(4,5).Width = 48;
        hoja.Column(9).Width = 64;
        Encabezado(hoja,10);
        hoja.Column(10).Hide();
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        return salida.ToArray();
    }

    private static void Encabezado(IXLWorksheet hoja, int columnas)
    {
        var cabecera = hoja.Range(1,1,1,columnas);
        cabecera.Style.Fill.BackgroundColor = XLColor.FromHtml("#691C32");
        cabecera.Style.Font.FontColor = XLColor.White;
        cabecera.Style.Font.Bold = true;
        hoja.Row(1).Height = 24;
        hoja.SheetView.FreezeRows(1);
        hoja.RangeUsed()!.SetAutoFilter();
    }

    public sealed record DetalleFila(int Fila,string Corporacion,int? Anio,string Categoria,string Campo,string Valor,string Detalle,string Cruce);

    public static DetalleFila Detallar(FilaHistorica f)
    {
        var o = f.Original;
        string campo = f.Campos.Count > 0 ? string.Join(" · ", f.Campos.Select(c => c.Campo))
            : f.Resultado == "DUPLICADA" ? "Registro" : f.Resultado == "INCOMPLETA" ? "Quincena"
            : string.IsNullOrWhiteSpace(o.Folio) ? Encabezados[4] : Encabezados[1];
        string valor = f.Campos.Count > 0 ? string.Join(" · ", f.Campos.Select(c => string.IsNullOrWhiteSpace(c.Valor) ? "(vacío)" : c.Valor))
            : f.Resultado == "INCOMPLETA" ? o.Fecha?.ToString("dd/MM/yyyy") ?? o.FechaOriginal
            : string.IsNullOrWhiteSpace(o.Folio) ? o.Nombre : o.Folio;
        string detalle = !f.TieneAviso && f.Ajustes.Length > 0 ? f.Ajustes : f.Detalle.Length > 0 ? f.Detalle : f.EstadoCruce == "LOCALIZADO"
            ? "Coincidencia localizada." : "Sin coincidencia admisible. Revisar en Pendientes RND.";
        var c = f.Coincidencia;
        string cruce = c == null ? EstadoLegible(f.EstadoCruce)
            : $"{EstadoLegible(f.EstadoCruce)} · {c.Metodo} · {c.Folio} · {c.NombrePr} · {c.FechaDetencion:dd/MM/yyyy} · {c.Entidad}";
        return new(f.Fila, f.Institucion ?? o.Corporacion, f.Periodo?.Inicio.Year,
            f.Categoria, CampoLegible(campo), valor, detalle, cruce);
    }

    public static byte[] Advertencias(IEnumerable<FilaHistorica> filas)
    {
        var avisos = filas.Where(f => f.TieneAviso).Select(Detallar)
            .Select(d => new IncidenciaValidacion("Observación", d.Fila, d.Campo,
                $"{d.Categoria} · {d.Detalle}", d.Valor,
                $"{d.Corporacion} · {d.Anio?.ToString() ?? "Sin quincena"}\n{d.Cruce}"));
        return ExportarResultados(avisos.ToList());
    }

    // Excel reserva el número 60 para el 29/02/1900 ficticio.
    private static double FechaExcel(DateTime fecha) =>
        fecha.ToOADate() - (fecha.Year == 1900 && fecha.Month <= 2 ? 1 : 0);

    public static byte[] Exportar(PrevioHistorico previo)
    {
        using var libro = new XLWorkbook();
        var hoja = libro.AddWorksheet("PREVIO - Sin valor de acuse");
        string[] columnas = ["Fila", ..Encabezados.Select(CampoLegible), "Corporación reconocida", "Inicio", "Fin", "Acción", "Folio vigente",
            "Detalle", "Cruce", "Corte del RND", "Faltas administrativas", "Método", "Folio localizado", "Nombre RND", "Fecha RND",
            "Entidad RND"];
        hoja.Cell(1,1).InsertData(new[] { columnas });
        IEnumerable<object?[]> datos = previo.Filas.Select(f =>
        {
            var o = f.Original;
            var c = f.Coincidencia;
            return new object?[] { f.Fila,o.Corporacion,o.Folio,(object?)o.Fecha ?? o.FechaOriginal,o.Autoridad,o.Nombre,
                o.Entidad,o.Fuero,f.Institucion,f.Periodo?.Inicio,f.Periodo?.Fin,
                f.Resultado == "INTEGRADA" ? (f.FolioBase == null ? "Crear entrega" : "Agregar a entrega") : f.Categoria,
                f.FolioBase,$"{f.Detalle} {f.Ajustes}".Trim(),EstadoLegible(f.EstadoCruce),f.FechaFuente?.ToString("dd/MM/yyyy"),f.FuenteFa == null ? "Sin consulta" : "Consultada",c?.Metodo,c?.Folio,c?.NombrePr,
                c?.FechaDetencion,c?.Entidad };
        });
        hoja.Columns(1,columnas.Length).Width = 25;
        foreach(int i in new[]{4,10,11,21}) hoja.Column(i).Style.DateFormat.Format = "dd/mm/yyyy";
        foreach(int i in new[]{5,6,14,20}) hoja.Column(i).Width = 54;
        Encabezado(hoja,columnas.Length);
        hoja.Range(1,15,1,columnas.Length).Style.Fill.BackgroundColor = XLColor.FromHtml("#22594D");
        using var salida = new MemoryStream();
        libro.SaveAs(salida);
        // ClosedXML construye la cabecera y los estilos. Escribir una fila a la vez evita
        // mantener hasta 2.4 millones de celdas del previo en memoria.
        salida.Position = 0;
        using(var documento = SpreadsheetDocument.Open(salida, true))
        {
            var parte = documento.WorkbookPart!.WorksheetParts.Single();
            using var lector = OpenXmlReader.Create(parte);
            lector.Read();
            var plantilla = (Worksheet)lector.LoadCurrentElement()!;
            lector.Close();
            var rango = hoja.Range(1,1,previo.Filas.Count+1,columnas.Length).RangeAddress.ToString();
            if(plantilla.SheetDimension != null) plantilla.SheetDimension.Reference = rango;
            plantilla.Elements<AutoFilter>().Single().Reference = rango;
            var formatoFecha = plantilla.Descendants<Column>().First(c => c.Min!.Value <= 4 && c.Max!.Value >= 4).Style;
            using var escritor = OpenXmlWriter.Create(parte);
            escritor.WriteStartElement(plantilla, plantilla.GetAttributes(), plantilla.NamespaceDeclarations);
            foreach(var nodo in plantilla.ChildElements)
            {
                if(nodo is not SheetData encabezado)
                {
                    escritor.WriteElement(nodo);
                    continue;
                }
                escritor.WriteStartElement(encabezado);
                escritor.WriteElement(encabezado.Elements<Row>().Single());
                uint numero = 1;
                foreach(var valores in datos)
                {
                    escritor.WriteStartElement(new Row { RowIndex=++numero });
                    foreach(var valor in valores)
                    {
                        var celda = valor switch
                        {
                            null => new Cell(),
                            int n => new Cell { CellValue = new CellValue(n) },
                            DateTime d => new Cell { StyleIndex = formatoFecha, CellValue = new CellValue(FechaExcel(d)) },
                            _ => new Cell { DataType = CellValues.InlineString,
                                InlineString = new InlineString(new Text(valor.ToString()!) { Space = SpaceProcessingModeValues.Preserve }) }
                        };
                        escritor.WriteElement(celda);
                    }
                    escritor.WriteEndElement();
                }
                escritor.WriteEndElement();
            }
            escritor.WriteEndElement();
        }
        return salida.ToArray();
    }
}
