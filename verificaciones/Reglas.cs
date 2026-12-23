#:project ../EficienciaMinisterialAPI/EficienciaMinisterialAPI.csproj
#:property JsonSerializerIsReflectionEnabledByDefault=true
using System.Data;
using ClosedXML.Excel;
using EficienciaMinisterialAPI.Models;
using EficienciaMinisterialAPI.Services;
using EficienciaMinisterialAPI.Repositories;

int fallos = 0;
void Probar(string nombre, Action accion)
{
    try { accion(); Console.WriteLine("OK " + nombre); }
    catch(Exception e) { fallos++; Console.WriteLine("ERROR " + nombre + ": " + e.Message); }
}
void Ver(bool valor, string mensaje) { if(!valor) throw new Exception(mensaje); }
void VerColor(IXLCell celda, string color = "#691C32")
{
    Ver(celda.Style.Fill.BackgroundColor == XLColor.FromHtml(color) &&
        celda.Style.Font.FontColor == XLColor.White && celda.Style.Font.Bold,
        $"Color incorrecto en {celda.Worksheet.Name} {celda.Address}");
}
Probar("Fiscalía acumulada conserva blancos, valida la bandera y rechaza revisiones vencidas", () =>
{
    var fecha = new DateTime(2026, 10, 1);
    FilaInformePr Fila(long id) => new()
    {
        IdRegistro = id, FolioEntrega = "EM-PR-1",
        PeriodoInicio = fecha, PeriodoFin = fecha.AddDays(14), FechaDetencion = fecha
    };
    var vigente = Fila(2);
    vigente.VersionFiscalia = 18;
    vigente.RespuestaFiscalia = """{"RECIBIDO POR FISCALÍA":"No","COMENTARIOS":"Respuesta anterior"}""";
    var filas = new List<FilaInformePr> { Fila(1), vigente, Fila(3) };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear(filas, [], acumulada: true)));
    var hoja = libro.Worksheet("Seguimiento");
    Ver(hoja.Cell(4,25).GetString() == "Respuesta anterior", "No precargó la respuesta vigente.");
    hoja.Cell(3,11).Value = "No";
    var nueva = ValidacionFiscalia.Revisar(libro, filas, [], acumulada: true);
    Ver(nueva.Errores.Count == 0 && nueva.NoRecibidos == 1, "Debe guardar solo la fila nueva contestada.");
    hoja.Cell(4,25).Value = "Corrección";
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], acumulada: true).Errores.Count == 1, "Aceptó una corrección con bandera apagada.");
    var permitida = ValidacionFiscalia.Revisar(libro, filas, [], acumulada: true, actualizaciones: true);
    Ver(permitida.Errores.Count == 0 && permitida.NoRecibidos == 2, "No aceptó la actualización autorizada.");
    vigente.VersionFiscalia = 19;
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], acumulada: true, actualizaciones: true).Errores.Count == 1, "Aceptó una versión vencida.");

    vigente.VersionFiscalia = null;
    vigente.RespuestaFiscalia = null;
    vigente.AvisoFiscalia = 24;
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], acumulada: true).Errores.Count == 1,
        "Aceptó el Excel anterior a la invalidación de la respuesta.");
    using var renovado = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear(filas, [], acumulada: true)));
    var hojaRenovada = renovado.Worksheet("Seguimiento");
    Ver(string.IsNullOrEmpty(hojaRenovada.Cell(4,11).GetString()), "Precargó la respuesta invalidada.");
    hojaRenovada.Cell(4,11).Value = "No";
    var recaptura = ValidacionFiscalia.Revisar(renovado, filas, [], acumulada: true);
    Ver(recaptura.Errores.Count == 0 && recaptura.NoRecibidos == 1,
        "La fila invalidada debe permitir una nueva respuesta con la bandera apagada.");
});
Probar("Corrección de origen exige la plantilla nueva completa", () =>
{
    var inicio = new DateTime(2026, 10, 1);
    var filas = new List<FilaInformePr> {
        new() { IdRegistro=1, FolioEntrega="EM-PR-1", PeriodoInicio=inicio, PeriodoFin=inicio.AddDays(14), FechaDetencion=inicio },
        new() { IdRegistro=2, FolioEntrega="EM-PR-2", PeriodoInicio=inicio, PeriodoFin=inicio.AddDays(14), FechaDetencion=inicio }
    };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear(filas, [], 12)));
    var hoja = libro.Worksheet("Seguimiento");
    hoja.Cell(3,11).Value = "No";
    hoja.Cell(4,11).Value = "No";
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], 13).Errores.Any(e => e.Campo=="Plantilla"), "Aceptó una descarga anterior.");
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], 12).Errores.Count==0, "Rechazó la plantilla vigente completa.");
    hoja.Row(4).Delete();
    Ver(ValidacionFiscalia.Revisar(libro, filas, [], 12).Errores.Any(e => e.Campo=="Precarga"), "Aceptó una recarga parcial.");
});
Probar("Fiscalía: campos obligatorios, catálogos y consistencia entre respuestas", () =>
{
    var fecha = new DateTime(2026, 10, 1);
    var filas = new List<FilaInformePr> { new() { IdRegistro = 1, FolioEntrega = "EM-PR-1",
        PeriodoInicio = fecha, PeriodoFin = fecha.AddDays(14), FechaDetencion = fecha } };
    var opciones = new List<PlantillaFiscaliaService.Opcion>
    {
        new() { Grupo = "MOTIVOS_LIBERTAD", Id = 1, Descripcion = "Motivo válido" },
        new() { Grupo = "DETENCION_ILEGAL", Id = 1, Descripcion = "Motivo válido" },
        new() { Grupo = "MOTIVO_NO_VINCULACION", Id = 1, Descripcion = "LIBERTAD EN SEDE MINISTERIAL" },
        new() { Grupo = "MOTIVO_NO_VINCULACION", Id = 2, Descripcion = "FENECER TÉRMINO CONSTITUCIONAL" },
        new() { Grupo = "MEDIDA_CAUTELAR", Id = 1, Descripcion = "Presentación periódica" },
        new() { Grupo = "MEDIDA_CAUTELAR", Id = 14, Descripcion = "XIV. PRISIÓN PREVENTIVA" },
        new() { Grupo = "DESCRIPCION_CONCLUSION", Id = 1, Descripcion = "Sentencia oral A" },
        new() { Grupo = "DESCRIPCION_CONCLUSION", Id = 2, Descripcion = "Sentencia oral B" },
        new() { Grupo = "DESCRIPCION_CONCLUSION", Id = 5, Descripcion = "Sobreseimiento" }
    };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear(filas, opciones)));
    var hoja = libro.Worksheet("Seguimiento");
    int[] obligatorias = [11, 12, 14, 15, 17, 19];

    void Caso(string nombre, bool valido, params (int Columna, string Valor)[] cambios)
    {
        for(var col = 11; col <= 25; col++) hoja.Cell(3, col).Value = "";
        foreach(var col in obligatorias) hoja.Cell(3, col).Value = col is 12 or 19 ? "No" : "Sí";
        hoja.Cell(3, 20).Value = "Presentación periódica";
        foreach(var (col, valor) in cambios) hoja.Cell(3, col).Value = valor;
        var errores = ValidacionFiscalia.Revisar(libro, filas, opciones).Errores;
        Ver((errores.Count == 0) == valido, nombre + ": " + string.Join(" / ", errores.Select(e => e.Detalle)));
    }

    Caso("Ruta completa sin campos opcionales", true);
    foreach(var col in obligatorias) Caso($"Campo obligatorio de la ruta completa {col}", false, (col, ""));
    Caso("No recibido ignora seguimiento", true, (11, "No"), (12, "Otro valor"), (24, "Conclusión"), (25, "Comentario"));
    Caso("Libertad sin motivo", false, (12, "Sí"));
    Caso("Libertad con motivo omite etapas posteriores", true, (12, "Sí"), (13, "Motivo válido"), (14, ""), (15, "Otro valor"));
    Caso("Audiencia inversa de libertad", false, (14, "No"));
    Caso("Detención ilegal sin motivo", false, (15, "No"));
    Caso("Detención ilegal con motivo omite vinculación", true, (15, "No"), (16, "Motivo válido"), (17, ""));
    Caso("No vinculación sin motivo", false, (17, "No"));
    Caso("No vinculación con motivo omite prisión", true, (17, "No"), (18, "FENECER TÉRMINO CONSTITUCIONAL"), (19, ""));
    Caso("El motivo de no vinculación contradice libertad", false, (17, "No"), (18, "LIBERTAD EN SEDE MINISTERIAL"));
    Caso("Juicio oral sin vinculación", false, (17, "No"), (18, "FENECER TÉRMINO CONSTITUCIONAL"), (23, "Sí"));
    Caso("Motivo de libertad colocado en una ruta sin libertad", false, (13, "Motivo válido"));
    Caso("Motivo de detención ilegal con detención legal", false, (16, "Motivo válido"));
    Caso("Motivo de no vinculación con vinculación afirmativa", false, (18, "FENECER TÉRMINO CONSTITUCIONAL"));
    Caso("Sin prisión preventiva requiere medida", false, (20, ""));
    Caso("Sin prisión preventiva valida el catálogo", false, (20, "Valor ajeno"));
    Caso("Sin prisión preventiva rechaza esa medida", false, (20, "Presentación periódica; XIV. PRISIÓN PREVENTIVA"));
    Caso("Con prisión preventiva permite medida vacía", true, (19, "Sí"), (20, ""));
    Caso("Con prisión preventiva valida medida informada", false, (19, "Sí"), (20, "Valor ajeno"));
    Caso("Con prisión preventiva y medida de catálogo", true, (19, "Sí"), (20, "XIV. PRISIÓN PREVENTIVA"));
    Caso("Abreviado incompatible con juicio oral", false, (22, "Sí"), (23, "Sí"));
    Caso("Conclusión informada fuera del catálogo", false, (24, "Conclusión libre"));
    Caso("Sentencia oral sin juicio iniciado", false, (24, "Sentencia oral A"));
    Caso("Sentencia oral con la ruta correcta", true, (22, "No"), (23, "Sí"), (24, "Sentencia oral A"));
});
Probar("Primer login obligatorio excepto cuentas con acceso de superusuario", () =>
{
    var cuenta = new UsuarioInfo { CambioPasswordPendiente = true, Accesos = [new() { Rol = "CONSULTA" }] };
    Ver(cuenta.DebeCambiarPassword, "Consulta debe cambiar contraseña");
    cuenta.Accesos.Add(new() { Rol = "SUPER_USUARIO" });
    Ver(!cuenta.DebeCambiarPassword, "Superusuario debe quedar exento aunque su acceso elegido sea consulta");
    cuenta.VersionCredenciales++;
    Ver(cuenta.DebeCambiarPassword, "Una contraseña restablecida exige cambio incluso con acceso de superusuario");
    cuenta.Accesos.RemoveAt(1);
    cuenta.CambioPasswordPendiente = false;
    Ver(!cuenta.DebeCambiarPassword, "No debe repetir el cambio después de completarlo");
});
var reglasRnd = new CriteriosCruceRnd
{
    DiasDetencion = 25, DistanciaNombre = 2, DistanciaFonetica = 5, PorcentajeDistancia = 25,
    PorcentajePalabras = 75, DistanciaPalabra = 1, DistanciaContenido = 10
};
var diaRnd = new DateTime(2026, 11, 2);
SolicitudRnd Solicitud(int fila, string nombre, DateTime? dia = null, byte entidad = 9, string original = "", string corregido = "") =>
    new(new(fila, "PRUEBA", original, dia ?? diaRnd, "", nombre, entidad, ""), original, corregido, ReglasCruceRnd.Nombre(nombre));
Probar("RND limpia y corrige sólo componentes corroborados de una copia del folio", () =>
{
    var inicio = new DateTime(2026,11,1);
    var fin = inicio.AddDays(14);
    var alias = new Dictionary<string,string> { ["VS"] = "VZ" };
    Ver(ReglasCruceRnd.CorregirFolio(" //VS/FF/7/02/11/2036/009//", diaRnd, inicio, fin, alias, out var fuera)
        == "VZ/FF/007/02112026/0009" && fuera, "Falló la reconstrucción o la advertencia del dato original.");
    Ver(ReglasCruceRnd.CorregirFolio("BC/FC/7/02102026/9", diaRnd,inicio,fin,null,out fuera)
        == "BC/FC/007/02102026/0009" && fuera, "Cambió el mes de una detención anterior válida.");
    Ver(ReglasCruceRnd.CorregirFolio("BC/FC/1234/02112026/5",diaRnd,inicio,fin,null,out _) == "", "Truncó un dígito significativo.");
    Ver(ReglasCruceRnd.EsFaltaAdministrativa("vz / I A /7/02112026/9"), "Se dejó pasar una falta administrativa formateada.");
});
Probar("RND da prioridad al folio original y después al corregido", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"Persona de prueba",original:"A",corregido:"B"),Solicitud(2,"Otra persona",original:"C",corregido:"D")],reglasRnd);
    s.PorFolio(new HashSet<string> {"A","B","D"});
    s.PorNombreExacto([new("X","PERSONA DE PRUEBA",diaRnd,9)],false);
    Ver(s.Localizados[1] == new EnlaceRnd("A",ReglasCruceRnd.Folio,false) && s.Localizados[2].Metodo == ReglasCruceRnd.FolioCorregido, "Orden de folios incorrecto.");
});
Probar("RND permite nombre exacto en la misma entidad con fecha de otro mes y repeticiones por policía", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"  Jésica  de-Luna ")],reglasRnd);
    var c = new CandidatoRnd("A","JESICA DELUNA",diaRnd.AddMonths(1),9);
    s.PorNombreExacto([c,c],false);
    Ver(s.Localizados[1] == new EnlaceRnd("A",ReglasCruceRnd.Exacto,true), "Duplicado por policía o diferencia de fecha anuló el nombre exacto.");
});
Probar("RND admite nombre exacto de otra entidad y mantiene las restricciones de faltas administrativas", () =>
{
    var fila = Solicitud(1, "Persona de prueba", entidad: 23);
    var otra = new CandidatoRnd("A", fila.Nombre, diaRnd, 9);
    var s = new AsignacionRnd([fila], reglasRnd);
    s.PorNombreExacto([otra], false);
    s.PorSimilitud([new("B", "PERSONA DE PRUEVA", diaRnd, 23)]);
    Ver(s.Localizados[1].Folio == "A", "Descartó el nombre exacto.");
    var fa = new AsignacionRnd([fila], reglasRnd);
    fa.PorNombreExacto([otra], true);
    Ver(fa.Localizados.Count == 0, "Una falta administrativa de otra entidad bloqueó la entrega.");
});
Probar("RND compara los homónimos de todas las entidades", () =>
{
    var fila = Solicitud(1, "Persona de prueba", entidad: 23);
    var otra = new CandidatoRnd("A", fila.Nombre, diaRnd, 9);
    var misma = new CandidatoRnd("B", fila.Nombre, diaRnd.AddDays(1), 23);
    var s = new AsignacionRnd([fila], reglasRnd);
    s.PorNombreExacto([otra, misma], false);
    Ver(s.Localizados[1] == new EnlaceRnd("A", ReglasCruceRnd.Exacto, false), "Se filtró por entidad el nombre exacto.");
});
Probar("RND mantiene el pendiente al reintentar cuando su mejor folio ya fue asignado", () =>
{
    var primera = Solicitud(1, "Persona Garcia");
    var segunda = Solicitud(2, "Persona Garcia", diaRnd.AddDays(1));
    foreach(var nombre in new[] { "PERSONA GARCIA", "PERSONA GRACIA", "PERSONA GARSSIAH" })
    {
        var cercano = new CandidatoRnd("A", nombre, diaRnd, 9);
        var lejano = new CandidatoRnd("B", nombre, diaRnd.AddDays(8), 9);
        void Cruzar(AsignacionRnd lote)
        {
            lote.PorNombreExacto([cercano, lejano], false);
            lote.PorSimilitud([cercano, lejano]);
        }
        var inicial = new AsignacionRnd([primera, segunda], reglasRnd);
        Cruzar(inicial);
        Ver(inicial.Localizados[1].Folio == "A" && inicial.Revisiones.ContainsKey(2), "Falló el conflicto inicial.");
        var pendientes = new AsignacionRnd([segunda], reglasRnd);
        pendientes.Reservar("A", primera.Nombre, diaRnd, 9);
        Cruzar(pendientes);
        Ver(pendientes.Revisiones.ContainsKey(2) && pendientes.Localizados.Count == 0, "El reintento promovió un folio más débil.");
    }
});
Probar("RND conserva empates con folios reservados y admite un nuevo candidato mejor", () =>
{
    var fila = Solicitud(1, "Nombre de prueba");
    var a = new CandidatoRnd("A", fila.Nombre, diaRnd.AddDays(-1), 9);
    var b = new CandidatoRnd("B", fila.Nombre, diaRnd.AddDays(1), 9);
    var s = new AsignacionRnd([fila], reglasRnd);
    s.Reservar("A", fila.Nombre, diaRnd.AddDays(-1), 9);
    s.PorNombreExacto([a, b], false);
    Ver(s.Revisiones.ContainsKey(1) && s.Localizados.Count == 0, "La reserva deshizo el empate.");
    var actualizado = new AsignacionRnd([fila], reglasRnd);
    actualizado.Reservar("A", fila.Nombre, diaRnd.AddDays(-1), 9);
    actualizado.PorNombreExacto([a, b, new("C", fila.Nombre, diaRnd, 9)], false);
    Ver(actualizado.Localizados[1].Folio == "C", "Se ignoró un folio nuevo más cercano.");
});
Probar("RND homónimos empatados quedan por revisar y no descienden a fonética", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"Nombre de prueba")],reglasRnd);
    s.PorNombreExacto([new("A","NOMBRE DE PRUEBA",diaRnd.AddDays(-1),9),new("B","NOMBRE DE PRUEBA",diaRnd.AddDays(1),9)],false);
    s.PorSimilitud([new("C","NOMBRE DE PRUEVA",diaRnd,9)]);
    Ver(s.Revisiones.ContainsKey(1) && !s.Localizados.ContainsKey(1), "Eligió un folio ambiguo.");
});
Probar("RND resuelve aproximación, fonética española y palabras contenidas", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"Persona Garcia"),Solicitud(2,"Yesica Vázquez"),Solicitud(3,"Juan Perez Lopez")],reglasRnd);
    s.PorSimilitud([new("A","PERSONA GRACIA",diaRnd,9),new("B","JESSICA VASQUEZ",diaRnd,9),new("C","JUAN CARLOS PEREZ LOPEZ",diaRnd,9)]);
    Ver(ReglasCruceRnd.Distancia("GARCIA","GRACIA",2)==1, "La transposición no contó como un cambio.");
    Ver(s.Localizados[1].Metodo == ReglasCruceRnd.Aproximado && s.Localizados[2].Metodo == ReglasCruceRnd.Fonetico
        && s.Localizados[3].Folio == "C" && s.Localizados[3].Metodo == ReglasCruceRnd.Fonetico, "No distinguió los tres casos.");
});
Probar("RND comparte candidatos sin mezclar fechas de inserción ni reservas", () =>
{
    var solicitud = Solicitud(1,"Persona García");
    var libre = new AsignacionRnd([solicitud], reglasRnd);
    var posterior = new AsignacionRnd([solicitud with { DesdeNombre = diaRnd.AddDays(1) }], reglasRnd);
    var reservado = new AsignacionRnd([solicitud], reglasRnd);
    reservado.Reservar("A","OTRA PERSONA",diaRnd,9);
    AsignacionRnd.PorNombreExacto([libre,posterior,reservado],[new("A",solicitud.Nombre,diaRnd,9,diaRnd)],false);
    Ver(libre.Localizados[1].Folio == "A" && posterior.Localizados.Count == 0 && reservado.Revisiones.ContainsKey(1),
        "Cambió el alcance de una reserva o del límite de inserción.");
});
Probar("RND conserva las asignaciones fonéticas independientes al compartir el índice", () =>
{
    var a = new AsignacionRnd([Solicitud(1,"Yesica Vázquez")],reglasRnd);
    var b = new AsignacionRnd([Solicitud(2,"Yesica Vázquez",diaRnd.AddDays(15))],reglasRnd);
    AsignacionRnd.PorSimilitud([a,b],[new("B","JESSICA VASQUEZ",diaRnd,9)]);
    Ver(a.Localizados[1].Metodo == ReglasCruceRnd.Fonetico && b.Localizados[2].Folio == "B",
        "Una quincena bloqueó a otra.");
});
Probar("RND limita similitud a entidad, mes, año y 25 días inclusivos", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"Persona Garcia")],reglasRnd);
    var c = new CandidatoRnd("A","PERSONA GRACIA",diaRnd.AddDays(26),9);
    s.PorSimilitud([c,c with {Fecha=diaRnd.AddMonths(-1)},c with {Fecha=diaRnd.AddYears(-1)},c with {Fecha=diaRnd,Entidad=1}]);
    Ver(s.Localizados.Count == 0, "Aceptó un candidato fuera de los límites.");
    s.PorSimilitud([c with {Fecha=diaRnd.AddDays(25)}]);
    Ver(s.Localizados[1].Folio == "A", "Excluyó el día 25.");
});
Probar("RND vuelve a evaluar la fecha y la entidad corregidas sin sustituir la captura por el nombre fonético", () =>
{
    var candidata = new CandidatoRnd("A", "JESSICA VASQUEZ", new DateTime(2026,11,30), 31);
    var captura = Solicitud(1, "Yesica Vázquez", new DateTime(2026,11,5), entidad: 23);
    var inicial = new AsignacionRnd([captura], reglasRnd);
    inicial.PorSimilitud([candidata]);
    Ver(inicial.Localizados.Count == 0, "Aceptó una coincidencia fonética de otra entidad.");
    var corregida = captura with { Registro = captura.Registro with { Entidad = 31 } };
    var nuevo = new AsignacionRnd([corregida], reglasRnd);
    nuevo.PorSimilitud([candidata with { Fecha = new DateTime(2026,10,31) }]);
    Ver(nuevo.Localizados.Count == 0, "Aceptó una coincidencia de otro mes por ser cercana.");
    nuevo.PorSimilitud([candidata]);
    Ver(nuevo.Localizados[1] == new EnlaceRnd("A", ReglasCruceRnd.Fonetico, true)
        && corregida.Registro.NombreDetenido == "Yesica Vázquez" && corregida.Registro.FechaDetencion.Day == 5,
        "Falló el límite de 25 días o se sustituyeron los datos informados.");
});
Probar("RND resuelve filas independientemente del orden y respeta los folios ya asignados", () =>
{
    var a = Solicitud(1,"Persona Garcia");
    var b = Solicitud(2,"Persona Garcio");
    foreach(var filas in new[] { new[] { a,b }, new[] { b,a } })
    {
        var s = new AsignacionRnd(filas,reglasRnd);
        s.PorSimilitud([new("A","PERSONA GARCIU",diaRnd,9)]);
        Ver(s.Localizados.Count == 0 && s.Revisiones.Count == 2, "Asignación al azar por orden de Excel.");
    }
    var reservada = new AsignacionRnd([a],reglasRnd);
    reservada.Reservar("A","OTRA PERSONA",diaRnd,9);
    reservada.PorSimilitud([new("A","PERSONA GRACIA",diaRnd,9)]);
    Ver(reservada.Revisiones.ContainsKey(1) && reservada.Localizados.Count == 0,"Reutilizó un folio de otra detención.");
    var doble = new AsignacionRnd([a,a with {Registro=a.Registro with {Fila=2,Corporacion="OTRA"}}],reglasRnd);
    doble.PorNombreExacto([new("A","PERSONA GARCIA",diaRnd,9)],false);
    Ver(doble.Localizados.Count==2 && doble.Localizados.Values.Select(c=>c.Folio).Distinct().Count()==1,"Perdió un reporte del mismo hecho.");
});
Probar("RND_FA exige fecha coincidente por nombre y deja sólo aviso con fecha distinta", () =>
{
    var s = new AsignacionRnd([Solicitud(1,"Persona prueba")],reglasRnd);
    s.PorNombreExacto([new("FA","PERSONA PRUEBA",diaRnd.AddDays(2),9)],true);
    Ver(!s.Localizados.Any() && s.AvisosFa.Contains(1), "Clasificó la advertencia como detención administrativa confirmada.");
});

Probar("RND aplica la ventana de inserción a cada fila de un lote mixto", () =>
{
    var reglas = new CriteriosCruceRnd { DesdeRnd = new(2025,1,1), InicioHistorico = new(2025,6,13), DiasAnticipacion = 7 };
    var inicio = new DateTime(2026,11,1);
    var vigente = Solicitud(1,"Nombre prueba") with {DesdeNombre=reglas.DesdeNombre(inicio,diaRnd)};
    var historica = Solicitud(2,"Otra prueba",diaRnd.AddMonths(-1)) with {DesdeNombre=reglas.DesdeNombre(inicio,diaRnd.AddMonths(-1))};
    Ver(vigente.DesdeNombre == inicio.AddDays(-7) && historica.DesdeNombre == new DateTime(2025,6,6), "Ventana calculada sobre la fecha equivocada.");
    var s = new AsignacionRnd([vigente,historica],reglasRnd);
    s.PorNombreExacto([new("A",vigente.Nombre,diaRnd,9,vigente.DesdeNombre.AddDays(-1)),new("B",historica.Nombre,diaRnd,9,historica.DesdeNombre)],false);
    Ver(!s.Localizados.ContainsKey(1) && s.Localizados[2].Folio=="B","La fila histórica amplió la ventana de otra fila o se excluyó el límite inferior.");
});
Probar("RND elige última tabla diaria válida, excluye FA y fechas futuras", () =>
{
    var tabla = CruceRndService.UltimaTabla(["tablero_rnd_20261108", "tablero_rnd_20261109_fa", "tablero_rnd_20261109", "tablero_rnd_20261110", "tablero_rnd_20260230", "tablero_rnd_20261109];DROP"], new DateTime(2026, 11, 9));
    Ver(tabla == "tablero_rnd_20261109", "Tabla diaria incorrecta");
    Ver(CruceRndService.UltimaTabla(["tablero_rnd_20261109_fa"], new DateTime(2026, 11, 9)) == null, "No debe usar FA como respaldo");
    Ver(CruceRndService.UltimaTabla(["tablero_rnd_20261107"], new DateTime(2026, 11, 9)) == "tablero_rnd_20261107", "Debe aceptar última carga disponible aunque falte la de hoy");
});
Probar("RND FA usa exclusivamente la última tabla válida de su propia serie", () =>
{
    var tablas = new[] { "tablero_rnd_20261109", "tablero_rnd_20261107_fa", "tablero_rnd_20261108_fa", "tablero_rnd_20261110_fa", "tablero_rnd_20260230_fa" };
    Ver(CruceRndService.UltimaTabla(tablas, new DateTime(2026, 11, 9), true) == "tablero_rnd_20261108_fa", "FA debe elegir su fecha independiente de normal");
    Ver(CruceRndService.UltimaTabla(["tablero_rnd_20261109"], new DateTime(2026, 11, 9), true) == null, "No se permite usar normal como FA");
});
Probar("Detalle del cruce muestra el método y oculta tablas e identificadores", () =>
{
    var registro = new RegistroCarga(2, "SSPC", "", new DateTime(2026, 10, 5), "", "PERSONA DE PRUEBA", 9, "");
    var coincidencia = new CoincidenciaRnd("FOLIO-PRUEBA", "10", "20", "30", "PERSONA DE PRUEBA", "NOMBRE MP", registro.FechaDetencion,
        "CIUDAD DE MEXICO", "FISCALIA", "FC", "Nombre PR + fecha");
    var cruce = new ResultadoCruceRnd("tablero_rnd_20261109", new DateTime(2026, 11, 9), new())
    {
        TablaFa = "tablero_rnd_20261108_fa", Administrativas = new() { [2] = [coincidencia] }
    };
    var detalle = CruceRndService.Detallar(registro, cruce);
    Ver(detalle.Mensaje.Contains("FA (no admisible)"), "No distingue FA");
    Ver(detalle.Cruce!.Contains("Nombre PR + fecha") && !detalle.Cruce.Contains("tablero_rnd")
        && detalle.Cruce.Contains("FOLIO-PRUEBA") && !detalle.Cruce.Contains("ID detenido"), "Detalle incompleto");
    using var libro = new XLWorkbook(new MemoryStream(ExcelCargaService.ExportarResultados([detalle])));
    Ver(libro.Worksheet(1).Cell(1, 6).GetString() == "Resultado del cruce", "Falta columna Excel");
    Ver(libro.Worksheet(1).Cell(2, 6).GetString() == detalle.Cruce, "El Excel perdió el detalle");
    var sin = CruceRndService.Detallar(registro, cruce with { Administrativas = new() });
    Ver(sin.Mensaje == "No localizado" && sin.Cruce!.Contains("09/11/2026") && !sin.Cruce.Contains("tablero_rnd"), "Falta trazabilidad de las tablas sin coincidencia");
});
Probar("Reporte PR valida filtros y paginación antes de consultar SQL", () =>
{
    new FiltrosInformePr().Validar();
    foreach(var filtro in new FiltrosInformePr[] {
        new() { Inicio = new DateTime(2026, 10, 1) }, new() { Pagina = 0 },
        new() { Anio = 1999 }, new() { Orden = "PeriodoInicio; DROP TABLE carga" },
        new() { OrdenResumen = "inexistente" }, new() { Tamano = 101 }, new() { Entidad = 0 }, new() { Entidad = 33 },
        new() { Inicio = new DateTime(2026, 10, 16), Fin = new DateTime(2026, 10, 1) }
    })
    {
        var rechazo = false;
        try { filtro.Validar(); } catch(ArgumentException) { rechazo = true; }
        Ver(rechazo, "Filtro inválido fue aceptado");
    }
});
Probar("Reporte PR Excel incluye resumen y detalle y conserva textos sin fórmulas", () =>
{
    var inicio = new DateTime(2026, 10, 1); var fin = new DateTime(2026, 10, 15);
    var informe = new InformePr(new() { Registros = 1 },
        [new() { PeriodoInicio = inicio, PeriodoFin = fin, Corporacion = "SSPC", Registros = 1, Pendientes = 1 }],
        [new() { PeriodoInicio = inicio, PeriodoFin = fin, Corporacion = "SSPC", FolioEntrega = "EM-PR-PRUEBA",
            NombreDetenido = "=1+1", FechaDetencion = new DateTime(2025, 6, 1), EstadoCruce = "PENDIENTE", Duplicado = true }], 1, 25);
    Ver(InformePrimerRespondienteExcel.NombreArchivo(informe) == "Reporte_PrimerRespondiente_01-10-2026_al_15-10-2026.xlsx", "Nombre debe usar sólo fechas");
    using var libro = new XLWorkbook(new MemoryStream(InformePrimerRespondienteExcel.Crear(informe)));
    Ver(libro.Worksheets.Count == 2, "Faltan hojas");
    foreach(var tabla in new[] { "resumen", "registros" })
    {
        using var individual = new XLWorkbook(new MemoryStream(InformePrimerRespondienteExcel.Crear(informe, tabla)));
        Ver(individual.Worksheets.Count == 1 && individual.Worksheet(1).Name.Equals(tabla, StringComparison.OrdinalIgnoreCase), "Descarga individual contiene otra tabla");
    }
    foreach(var pagina in libro.Worksheets)
    {
        VerColor(pagina.Cell(1, 1));
        Ver(pagina.Tables.Single().Theme == XLTableTheme.None, "Tema predeterminado en informe");
    }
    Ver(libro.Worksheet("Registros").Cell(2, 7).GetString() == "=1+1" && !libro.Worksheet("Registros").Cell(2, 7).HasFormula, "Nombre interpretado como fórmula");
    Ver(libro.Worksheet("Registros").Cell(2, 6).GetDateTime() == new DateTime(2025, 6, 1), "No debe cambiar fecha de detención al periodo de entrega");
    Ver(libro.Worksheet("Registros").Cell(2, 12).GetString() == "SI", "Falta bandera de duplicado");
    Ver(libro.Worksheet("Resumen").Cell(2, 9).GetValue<int>() == 1, "Pendientes no deben presentarse como no localizados");
});
Probar("Plantilla fiscalía admite alcance estatal y nacional sin institución", () =>
{
    Ver(PlantillaFiscaliaService.TieneAcceso(new() { Rol = "SUPER_USUARIO" }), "Superusuario sin acceso");
    Ver(PlantillaFiscaliaService.TieneAcceso(new() { Rol = "FISCALIA", Ambito = "NACIONAL" }), "Fiscalía nacional sin acceso");
    Ver(PlantillaFiscaliaService.TieneAcceso(new() { Rol = "FISCALIA", Ambito = "ESTATAL", Entidad = 9 }), "Fiscalía estatal sin acceso");
    foreach(var u in new UsuarioInfo[] {
        new() { Rol = "PRIMER_RESPONDIENTE", Ambito = "NACIONAL" },
        new() { Rol = "CONSULTA", Ambito = "NACIONAL" },
        new() { Rol = "FISCALIA", Ambito = "ESTATAL" },
        new() { Rol = "FISCALIA", Ambito = "ESTATAL", Entidad = 33 },
        new() { Rol = "FISCALIA", Ambito = "FEDERAL" }
    }) Ver(!PlantillaFiscaliaService.TieneAcceso(u), "Acceso inválido autorizado");
});
Probar("Plantilla fiscalía conserva filas y deja seguimiento vacío con listas ministeriales", () =>
{
    var registro = new FilaInformePr { PeriodoInicio = new(2026, 10, 1), PeriodoFin = new(2026, 10, 15),
        FolioRnd = "", FolioEntrega = "EM-PR-2026-1", NombreDetenido = "=1+1", FechaDetencion = new(2026, 9, 30) };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear([registro, registro], [new() { Grupo = "MEDIDA_CAUTELAR", Descripcion = "Prueba" }])));
    var hoja = libro.Worksheet("Seguimiento");
    VerColor(hoja.Cell(2, 1));
    VerColor(hoja.Cell(2, 11), "#22594D");
    VerColor(hoja.Cell(2, 26), "#785C36");
    VerColor(libro.Worksheet("Catálogos").Cell(1, 1));
    VerColor(libro.Worksheet("Instrucciones").Cell(1, 1));
    Ver(hoja.LastRowUsed()!.RowNumber() == 4, "Se perdieron filas repetidas");
    Ver(hoja.Cell(3, 7).GetString() == "=1+1" && !hoja.Cell(3, 7).HasFormula, "Texto convertido a fórmula");
    Ver(hoja.Cell(3, 6).GetDateTime() == new DateTime(2026, 9, 30), "Fecha original alterada");
    Ver(hoja.Range(3, 11, 4, 23).Cells().All(c => c.IsEmpty()), "Respuesta ministerial precargada");
    Ver(hoja.DataValidations.Any(), "Faltan listas de captura");
    Ver(libro.Worksheets.Count == 3, "Faltan catálogos o instrucciones");
});
Probar("Eliminar rechaza la cuenta propia antes de acceder a SQL", () =>
{
    var configuracion = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
    var repositorio = new UsuarioRepository(new EficienciaMinisterialAPI.Data.SqlConnectionFactory(configuracion));
    var resultado = repositorio.EliminarAsync(7, 7).GetAwaiter().GetResult();
    Ver(!resultado.Eliminado && !resultado.NoExiste && resultado.Mensaje.Contains("propia"), "Cuenta propia no protegida");
});
Probar("Reactivar la propia cuenta activa no consulta SQL ni recupera sesiones", () =>
{
    var configuracion = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
    var repositorio = new UsuarioRepository(new EficienciaMinisterialAPI.Data.SqlConnectionFactory(configuracion));
    var resultado = repositorio.ReactivarAsync(7, 7).GetAwaiter().GetResult();
    Ver(!resultado.Reactivado && !resultado.NoExiste && resultado.Mensaje.Contains("activa"), "Reactivación propia inválida");
});
UsuarioInfo usuario = new() { Institucion = "SEDENA", Ambito = "ESTATAL", Entidad = 9 };
// Datos sintéticos exclusivos de estas pruebas. La aplicación obtiene los catálogos desde SQL.
var catalogo = new CatalogoCaptura
{
    Entidades = new() { ["CIUDAD DE MEXICO"] = 9, ["CDMX"] = 9, ["MEXICO"] = 15 },
    Corporaciones = new() { ["SEDENA"] = "SEDENA", ["DEFENSA"] = "SEDENA", ["SEMAR"] = "SEMAR" },
    Fueros = new() { ["FC"] = "FC", ["Fuero común"] = "FC", ["FF"] = "FF", ["Fuero federal"] = "FF" }
};
var perfiles = new List<PerfilInfo>
{
    new() { Codigo = "SUPER_USUARIO" },
    new() { Codigo = "CONSULTA", PermiteEstatal = true },
    new() { Codigo = "PRIMER_RESPONDIENTE", PermiteEstatal = true, RequiereInstitucion = true }
};
var ambitos = new List<AmbitoInfo>
{
    new() { Codigo = "NACIONAL" }, new() { Codigo = "ESTATAL", RequiereEntidad = true }
};
(List<RegistroCarga> Registros, List<ErrorFila> Errores, List<ErrorFila> Avisos) Leer(byte[] bytes, UsuarioInfo cuenta, CatalogoCaptura opciones)
{
    return ExcelCargaService.Leer(bytes, cuenta, opciones, 20000);
}
byte[] CambiarCelda(byte[] bytes, int fila, int columna, string valor)
{
    using var memoria = new MemoryStream(bytes);
    using var libro = new XLWorkbook(memoria);
    libro.Worksheet(1).Cell(fila, columna).Value = valor;
    using var salida = new MemoryStream();
    libro.SaveAs(salida);
    return salida.ToArray();
}
byte[] Libro(string folio, string nombre, string autoridad = "", string fuero = "", string entidad = "CDMX", bool dos = false, DateTime? fecha = null)
{
    using var libro = new XLWorkbook(); var hoja = libro.AddWorksheet("PLANTILLA");
    for(int c = 0; c < 7; c++) hoja.Cell(1, c + 1).Value = ExcelCargaService.Encabezados[c];
    for(int f = 2; f <= (dos ? 3 : 2); f++)
    {
        hoja.Cell(f, 1).Value = "SEDENA"; hoja.Cell(f, 2).Value = folio;
        hoja.Cell(f, 3).Value = (fecha ?? new DateTime(2026, 10, 5)); hoja.Cell(f, 4).Value = autoridad;
        hoja.Cell(f, 5).Value = dos ? nombre + " " + f : nombre; hoja.Cell(f, 6).Value = entidad; hoja.Cell(f, 7).Value = fuero;
    }
    using var m = new MemoryStream(); libro.SaveAs(m); return m.ToArray();
}
Probar("Nombre normalizado", () => Ver(ExcelCargaService.Normalizar("  José   PéREZ \t López ") == "JOSE PEREZ LOPEZ", "Acentos o espacios no normalizados"));
Probar("Excel previo conserva las filas sin cruce y separa el dato informado de las coincidencias", () =>
{
    var fecha = new DateTime(2026, 10, 1);
    var fila = new FilaPrevio(fecha, fecha.AddDays(14), "GN", "Nuevo", 55, "Original", fecha,
        "Autoridad", "Persona", "Entidad", "FF", "NO_LOCALIZADO", fecha, null);
    var cruce = new CoincidenciaRnd("Encontrado", "001", "002", null, "Persona RND", "", fecha, "Entidad", "", "FF", "NOMBRE");
    var json = System.Text.Json.JsonSerializer.Serialize(new[] { cruce, cruce with { Folio = "Segundo" } });
    using var libro = new XLWorkbook(new MemoryStream(PrevioCargaExcel.Crear([fila, fila with { Origen="Confirmado", Estado="LOCALIZADO", Coincidencias=json }])));
    var hoja = libro.Worksheet(1);
    Ver(hoja.SheetView.SplitColumn == 0 && hoja.SheetView.SplitRow == 2, "El previo debe fijar solo los encabezados");
    Ver(hoja.Cell(1,1).GetString().Contains("PREVIO") && hoja.LastRowUsed()!.RowNumber()==4, "Identificación o total incorrectos");
    Ver(hoja.Cell(3,4).GetString()=="Original" && hoja.Cell(3,13).IsEmpty(), "Se perdió el pendiente");
    Ver(hoja.Cell(4,13).GetString().Replace("\r","")=="Encontrado\nSegundo" && hoja.Cell(4,1).GetString()=="Confirmado", "Cruces incompletos");
});
Probar("CSV con acentos, separadores, fechas y comillas conserva los datos de la plantilla", () =>
{
    foreach(var sep in new[] { ",", ";" })
    {
        var texto = string.Join(sep, ExcelCargaService.Encabezados) + "\r\n" +
            string.Join(sep, "SEDENA", "", sep == "," ? "5/10/2026" : "2026-10-05", "\"Fiscalía, sede; 2\"", "José Pérez", "CDMX", "");
        var bytes = sep == "," ? System.Text.Encoding.UTF8.GetBytes("\uFEFF" + texto)
            : System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(texto);
        var resultado = ExcelCargaService.Leer(bytes, usuario, catalogo, 10, ".csv");
        Ver(resultado.Errores.Count == 0 && resultado.Registros.Single() ==
            Leer(Libro("", "José Pérez", "Fiscalía, sede; 2"), usuario, catalogo).Registros.Single(), "El CSV difiere del Excel");
    }
});
Probar("CSV rechaza fecha inexistente, fórmula, columnas desplazadas y exceso de filas", () =>
{
    var encabezado = string.Join(",", ExcelCargaService.Encabezados) + "\n";
    var fila = "SEDENA,,31/02/2026,,=1+1,CDMX,\n";
    var resultado = ExcelCargaService.Leer(System.Text.Encoding.UTF8.GetBytes(encabezado + fila), usuario, catalogo, 1, ".csv");
    Ver(resultado.Errores.Any(e => e.Campo == "FECHA_DETENCION") && resultado.Errores.Any(e => e.Campo == "NOMBRE_DETENIDO"), "Validaciones omitidas");
    foreach(var datos in new[] { fila + fila, "SEDENA,,01/01/2026" })
    {
        try { ExcelCargaService.Leer(System.Text.Encoding.UTF8.GetBytes(encabezado + datos), usuario, catalogo, 1, ".csv"); }
        catch(FormatException) { continue; }
        throw new Exception("CSV inválido aceptado");
    }
});
Probar("XLS binario conserva la fecha y rechaza fórmulas", () =>
{
    static byte[] Ejemplo(string nombre, [System.Runtime.CompilerServices.CallerFilePath] string ruta = "") =>
        File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(ruta)!, "ejemplos", nombre));
    var resultado = ExcelCargaService.Leer(Ejemplo("normal.xls"), usuario, catalogo, 10, ".xls");
    Ver(resultado.Registros.Single() == Leer(Libro("", "José Pérez"), usuario, catalogo).Registros.Single(), "XLS distinto de XLSX");
    try { ExcelCargaService.Leer(Ejemplo("formula.xls"), usuario, catalogo, 10, ".xls"); }
    catch(FormatException ex) when(ex.Message.Contains("fórmulas")) { return; }
    throw new Exception("Fórmula aceptada");
});
Probar("XLSM admite la misma plantilla de detenciones", () =>
{
    using var datos = new MemoryStream();
    datos.Write(Libro("", "José Pérez"));
    datos.Position = 0;
    using(var doc = DocumentFormat.OpenXml.Packaging.SpreadsheetDocument.Open(datos, true))
        doc.ChangeDocumentType(DocumentFormat.OpenXml.SpreadsheetDocumentType.MacroEnabledWorkbook);
    Ver(ExcelCargaService.Leer(datos.ToArray(), usuario, catalogo, 10, ".xlsm").Registros.Count == 1, "No leyó XLSM");
});
Probar("Sin folio con nombre y opcionales vacíos", () => Ver(Leer(Libro("", "José Pérez"), usuario, catalogo).Errores.Count == 0, "Campos opcionales rechazados"));
Probar("Folio sin nombre", () => Ver(Leer(Libro("BC/FC/004/05102026/0068", ""), usuario, catalogo).Errores.Count == 0, "Folio válido rechazado"));
Probar("Sin folio ni nombre se rechaza", () => Ver(Leer(Libro("", ""), usuario, catalogo).Errores.Any(e => e.Campo == "NOMBRE_DETENIDO"), "No se detectó identidad vacía"));
Probar("Folio mal formado se conserva para cruce", () => Ver(Leer(Libro("FOLIO-POR-REVISAR", "José Pérez"), usuario, catalogo).Registros.Count == 1, "No permitió el respaldo por nombre"));
foreach(var tipo in new[] { "IA", "AI" }) Probar("Falta administrativa " + tipo, () => Ver(Leer(Libro($"BC/{tipo}/004/05102026/0068", "José Pérez"), usuario, catalogo).Errores.Any(e => e.Campo == "FOLIO_RND"), "Se aceptó falta administrativa"));
Probar("Otra entidad se rechaza", () => Ver(Leer(Libro("", "José Pérez", entidad: "MEXICO"), usuario, catalogo).Errores.Any(e => e.Campo == "ENTIDAD_DETENCION"), "Se mezcló alcance estatal"));
Probar("Varias personas/filas por folio no se eliminan", () => Ver(Leer(Libro("BC/FC/004/05102026/0068", "José Pérez", dos: true), usuario, catalogo).Registros.Count == 2, "Se descartaron filas duplicadas"));
Probar("Accesos separados por entidad e institución", () =>
{
    var u = new UsuarioInfo { Accesos = [new() { Id = 1, Rol = "PRIMER_RESPONDIENTE", Institucion = "SEDENA", Ambito = "ESTATAL", Entidad = 9 }, new() { Id = 2, Rol = "CONSULTA", Ambito = "ESTATAL", Entidad = 15 }] };
    Ver(u.SeleccionarAcceso(1) && u.Entidad == 9 && u.Institucion == "SEDENA", "Contexto incorrecto");
    Ver(u.SeleccionarAcceso(2) && u.Entidad == 15 && u.Institucion == null && u.Rol == "CONSULTA", "Se mezclaron asignaciones");
    Ver(!u.SeleccionarAcceso(999), "Se aceptó acceso ajeno");
});
Probar("Superusuario estatal se rechaza", () =>
{
    try { UsuarioService.ValidarEstructuraAccesos([new() { Rol = "SUPER_USUARIO", Ambito = "ESTATAL", Entidad = 9 }], perfiles, ambitos); }
    catch(ArgumentException) { return; }
    throw new Exception("Se aceptó alcance inválido");
});
Probar("Consulta distingue los módulos incluso con el mismo alcance", () =>
{
    var pr = new AccesoUsuario { Id=1, Rol="CONSULTA", ModuloConsulta="PRIMER_RESPONDIENTE", Ambito="NACIONAL" };
    var fiscalia = new AccesoUsuario { Id=2, Rol="CONSULTA", ModuloConsulta="FISCALIA", Ambito="NACIONAL" };
    UsuarioService.ValidarEstructuraAccesos([pr, fiscalia], perfiles, ambitos);
    var u = new UsuarioInfo { Accesos = [pr, fiscalia] };
    Ver(u.SeleccionarAcceso(1) && u.ModuloConsulta=="PRIMER_RESPONDIENTE" && u.SeleccionarAcceso(2)
        && u.ModuloConsulta=="FISCALIA", "Se mezclaron los módulos");
    fiscalia.Institucion = "SEDENA";
    try { UsuarioService.ValidarEstructuraAccesos([fiscalia], perfiles, ambitos); }
    catch(ArgumentException) { return; }
    throw new Exception("Se aceptó corporación en Fiscalía");
});
Probar("Asignaciones repetidas se rechazan", () =>
{
    try { UsuarioService.ValidarEstructuraAccesos([new() { Rol = "CONSULTA", ModuloConsulta = "AMBOS", Ambito = "NACIONAL" }, new() { Rol = "CONSULTA", ModuloConsulta = "AMBOS", Ambito = "NACIONAL" }], perfiles, ambitos); }
    catch(ArgumentException) { return; }
    throw new Exception("Se aceptó duplicado");
});
Probar("Se rechaza otra corporación aunque esté en el catálogo", () =>
{
    var bytes = CambiarCelda(Libro("", "Persona de prueba"), 2, 1, "SEMAR");
    Ver(Leer(bytes, usuario, catalogo).Errores.Any(e => e.Campo == "CORPORACION"), "Se aceptó una corporación ajena");
});
Probar("Se rechaza corporación ausente del catálogo", () =>
{
    var bytes = CambiarCelda(Libro("", "Persona de prueba"), 2, 1, "DESCONOCIDA");
    Ver(Leer(bytes, usuario, catalogo).Errores.Any(e => e.Campo == "CORPORACION"), "Se aceptó una corporación desconocida");
});
Probar("Las equivalencias vienen del catálogo recibido", () =>
{
    var bytes = CambiarCelda(Libro("", "Persona de prueba"), 2, 1, "DEFENSA");
    Ver(Leer(bytes, usuario, catalogo).Registros.Single().Corporacion == "SEDENA", "No se aplicó el alias del catálogo");
});
Probar("No hay equivalencias implícitas fuera del catálogo", () =>
{
    var sinAlias = new CatalogoCaptura { Entidades = catalogo.Entidades, Corporaciones = new() { ["SEDENA"] = "SEDENA" }, Fueros = catalogo.Fueros };
    var bytes = CambiarCelda(Libro("", "Persona de prueba"), 2, 1, "SECRETARIA DE LA DEFENSA NACIONAL");
    Ver(Leer(bytes, usuario, sinAlias).Errores.Any(e => e.Campo == "CORPORACION"), "Persistió un alias fijo en el código");
});
Probar("El alcance nacional admite entidades distintas", () =>
{
    var nacional = new UsuarioInfo { Rol = "PRIMER_RESPONDIENTE", Institucion = "SEDENA", Ambito = "NACIONAL" };
    Ver(Leer(Libro("", "Persona de prueba", entidad: "MEXICO"), nacional, catalogo).Errores.Count == 0, "Se restringió indebidamente el alcance nacional");
});
Probar("Una fila ajena produce error aunque las demás sean válidas", () =>
{
    var bytes = CambiarCelda(Libro("", "Persona de prueba", dos: true), 3, 6, "MEXICO");
    Ver(Leer(bytes, usuario, catalogo).Errores.Any(e => e.Fila == 3 && e.Campo == "ENTIDAD_DETENCION"), "Se omitió el alcance en una fila posterior");
});
Probar("Fuero debe estar en el catálogo recibido", () =>
{
    var sinFuero = new CatalogoCaptura { Entidades = catalogo.Entidades, Corporaciones = catalogo.Corporaciones, Fueros = [] };
    Ver(Leer(Libro("", "Persona de prueba", fuero: "Fuero común"), usuario, sinFuero).Errores.Any(e => e.Campo == "TIPO_FUERO"), "Persistió un fuero fijo en el código");
});
Probar("Límite de filas configurado", () =>
{
    Ver(ExcelCargaService.Leer(Libro("", "Persona de prueba", dos: true), usuario, catalogo, 1).Errores.Any(e => e.Campo == "ARCHIVO"), "Se ignoró el límite configurado");
});
Probar("Etiqueta del periodo usa sus fechas reales", () =>
{
    Ver(new PeriodoInfo { Inicio = new DateTime(2084, 2, 16), Fin = new DateTime(2084, 2, 29) }.Nombre == "Segunda quincena de febrero 2084", "El periodo depende de una lista fija");
});
foreach(var fecha in new[] { new DateTime(2026, 9, 30), new DateTime(2025, 6, 1), new DateTime(2026, 10, 1), new DateTime(2026, 10, 15) })
{
    Probar("El periodo de entrega permite fechas anteriores: " + fecha.ToString("yyyy-MM-dd"), () =>
    {
        var resultado = Leer(Libro("", "Persona de prueba", fecha: fecha), usuario, catalogo);
        Ver(resultado.Errores.Count == 0 && resultado.Registros.Count == 1, "Se rechazó una fecha anterior permitida por el cuestionario");
    });
}
Probar("Excel de validación incluye errores y observaciones completos", () =>
{
    var filas = Enumerable.Range(1, 45).Select(i => new IncidenciaValidacion(i % 2 == 0 ? "Error" : "Observación", i + 1, "CORPORACION", "Detalle " + i)).ToList();
    filas.Add(new("Observación", null, "", "Cruce con RND pendiente"));
    using var memoria = new MemoryStream(ExcelCargaService.ExportarResultados(filas));
    using var libro = new XLWorkbook(memoria);
    var hoja = libro.Worksheet(1);
    Ver(hoja.LastRowUsed()!.RowNumber() == filas.Count + 1, "El Excel contiene solo una página");
    Ver(hoja.Cell(2, 1).GetString() == "Observación" && hoja.Cell(3, 1).GetString() == "Error", "No se incluyeron ambos tipos");
    Ver(hoja.Cell(2, 2).GetValue<int>() == 2 && hoja.Cell(47, 2).IsEmpty(), "Se alteraron las filas o el aviso general");
    Ver(hoja.Cell(47, 5).GetString() == "Cruce con RND pendiente", "Se perdió el aviso general");
});
Probar("Texto del reporte no se convierte en fórmula", () =>
{
    using var memoria = new MemoryStream(ExcelCargaService.ExportarResultados([new("Error", 2, "CAMPO", "=1+1")]));
    using var libro = new XLWorkbook(memoria);
    Ver(!libro.Worksheet(1).Cell(2, 5).HasFormula && libro.Worksheet(1).Cell(2, 5).GetString() == "=1+1", "Se interpretó texto como fórmula");
});
Probar("Error conserva el valor original sin normalizar", () =>
{
    var bytes = CambiarCelda(Libro("", "Persona de prueba"), 2, 7, "  FUERON COMUN  ");
    Ver(Leer(bytes, usuario, catalogo).Errores.Single(e => e.Campo == "TIPO_FUERO").Valor == "  FUERON COMUN  ", "Se perdió el valor original");
});
Probar("No se anticipan advertencias antes del resultado de RND", () =>
{
    var resultado = Leer(Libro("folio a revisar", "Persona de prueba"), usuario, catalogo);
    Ver(resultado.Avisos.Count == 0 && resultado.Registros.Count == 1, "Se anticipó el resultado del cruce");
});
Probar("Excel exporta el valor original como texto", () =>
{
    using var memoria = new MemoryStream(ExcelCargaService.ExportarResultados([new("Error", 84, "TIPO_FUERO", "No reconocido", "FUERON COMUN"), new("Error", 85, "FOLIO_RND", "Revisar", "=1+1")]));
    using var libro = new XLWorkbook(memoria);
    Ver(libro.Worksheet(1).Cell(2, 4).GetString() == "FUERON COMUN", "Falta el valor original");
    Ver(!libro.Worksheet(1).Cell(3, 4).HasFormula, "Se interpretó el valor como fórmula");
});
Probar("Lote conserva todas las filas, duplicados y campos", () =>
{
    var id = Guid.NewGuid();
    var registros = Enumerable.Range(2, 2000).Select(f => new RegistroCarga(f, "SEDENA", "FOLIO REPETIDO", new DateTime(2026, 10, 5), "Autoridad de prueba", "Persona de prueba", 9, "FC")).ToList();
    registros.Add(new(2002, "SEDENA", "", new DateTime(2025, 6, 1), "", "Persona sin folio", 9, "", ""));
    using var datos = CargaRepository.PrepararRegistros(id, registros);
    Ver(datos.Rows.Count == 2001 && datos.Columns.Count == 13, "Se perdieron filas o columnas");
    for(var indice = 0; indice < registros.Count; indice++)
    {
        var fila = datos.Rows[indice];
        var esperado = registros[indice];
        Ver((Guid)fila["id_carga"] == id && (int)fila["fila"] == esperado.Fila
            && (string)fila["corporacion"] == esperado.Corporacion && (string)fila["folio_rnd"] == esperado.FolioRnd
            && (DateTime)fila["fecha_detencion"] == esperado.FechaDetencion && (string)fila["autoridad_puesta"] == esperado.AutoridadPuesta
            && (string)fila["nombre_detenido"] == esperado.NombreDetenido && (byte)fila["entidad"] == esperado.Entidad
            && (string)fila["tipo_fuero"] == esperado.TipoFuero
            && (string)fila["nombre_detenido_original"] == esperado.NombreDetenido
            && (DateTime)fila["fecha_detencion_original"] == esperado.FechaDetencion
            && (byte)fila["entidad_original"] == esperado.Entidad
            && fila.Field<string?>("folio_rnd_original") == esperado.FolioRndOriginal, "Se alteró un campo en el lote");
    }
});
Probar("Ampliación conserva el folio en la previa y requiere consentimiento separado", () =>
{
    var carga = new CargaInfo { Estado = "VALIDADA", Folio = "EM-PR-2026-500", TotalRegistros = 150,
        PeriodoInicio = new(2026, 12, 1), PeriodoFin = new(2026, 12, 15), CreadoUtc = new(2026, 12, 3) };
    var texto = System.Text.Encoding.Latin1.GetString(AcuseCargaService.Crear(carga, localizados: 125));
    Ver(texto.Contains(carga.Folio) && texto.Contains("Total proyectado") && !texto.Contains("folio se asignar"), "Vista previa de ampliación incorrecta");
    Ver(!new ConfirmarCargaRequest(Guid.NewGuid(), true).AceptaAgregar, "Aceptar pendientes no autoriza ampliar");
});
Probar("Acuse PDF previo y definitivo se generan en memoria", () =>
{
    var carga = new CargaInfo { Id = Guid.NewGuid(), Institucion = "SSPC", Estado = "VALIDADA", NombreArchivo = "Prueba de carga.xlsx", PeriodoInicio = new DateTime(2026, 10, 1), PeriodoFin = new DateTime(2026, 10, 15), TotalRegistros = 1998, CreadoUtc = new DateTime(2026, 11, 9, 20, 0, 0) };
    var previo = AcuseCargaService.Crear(carga);
    Ver(System.Text.Encoding.Latin1.GetString(previo).StartsWith("%PDF-1.4"), "No se generó un PDF");
    Ver(AcuseCargaService.NombreArchivo(carga, "Acuse", "pdf").Contains("Vista_previa"), "El previo parece definitivo");
    Ver(AcuseCargaService.NombreArchivo(carga, "Acuse", "pdf") == "Acuse_PrimerRespondiente_01-10-2026_al_15-10-2026_Vista_previa.pdf", "El nombre previo expone datos técnicos");
    carga.Estado = "CONFIRMADA";
    carga.Folio = "EM-PR-2026-1";
    carga.ConfirmadoUtc = carga.CreadoUtc;
    var definitivo = AcuseCargaService.Crear(carga);
    var texto = System.Text.Encoding.Latin1.GetString(definitivo);
    Ver(texto.Contains("EM-PR-2026-1") && texto.Contains("14:00:00"), "Falta folio o la hora no corresponde a México");
    Ver(AcuseCargaService.NombreArchivo(carga, "Acuse", "pdf") == "Acuse_PrimerRespondiente_01-10-2026_al_15-10-2026.pdf", "Nombre incorrecto");
    var carpeta = Environment.GetEnvironmentVariable("EM_QA_SALIDA");
    if(!string.IsNullOrWhiteSpace(carpeta))
    {
        Directory.CreateDirectory(carpeta);
        File.WriteAllBytes(Path.Combine(carpeta, "acuse-previo.pdf"), previo);
        File.WriteAllBytes(Path.Combine(carpeta, "acuse-confirmado.pdf"), definitivo);
    }
});
Probar("Excel de datos se reconstruye sin binarios guardados", () =>
{
    using var memoria = new MemoryStream(ExcelCargaService.GenerarArchivo([new("SSPC", "BC/FC/004/05102026/0068", new DateTime(2026, 10, 5), "Autoridad", "Persona de prueba", "CIUDAD DE MEXICO", "Fuero común")]));
    using var libro = new XLWorkbook(memoria);
    Ver(libro.Worksheet(1).Tables.Single().Theme == XLTableTheme.None, "Estilo de tabla predeterminado en descarga");
    VerColor(libro.Worksheet(1).Cell(1, 1));
    Ver(libro.Worksheet(1).Cell(1, 7).GetString() == "Tipo de fuero" && libro.Worksheet(1).Cell(1, 8).IsEmpty(), "Encabezados incorrectos");
    Ver(libro.Worksheet(1).Cell(2, 3).GetDateTime() == new DateTime(2026, 10, 5), "Fecha reconstruida como texto");
    Ver(libro.Worksheet(1).Cell(2, 5).GetString() == "Persona de prueba", "Se perdió el dato persistido");
});
List<FilaHistorica> LeerHistorico(byte[] bytes, int maximo = 20, Dictionary<string,(byte Id,string Nombre)>? prefijos = null, Guid? origen = null)
{
    var inicio = new DateTime(2026, 10, 1);
    return HistoricoExcel.Leer(bytes, new LimitesCarga { MaximoEntradasZip = 100, MaximoDescomprimidoBytes = 2000000 },
        maximo, catalogo, [new() { Id=1, Inicio=inicio, Fin=inicio.AddDays(14) },
            new() { Id=2, Inicio=inicio.AddDays(15), Fin=inicio.AddDays(30) }], new HashSet<string> { "SIN DATO" }, inicio.AddDays(30), prefijos:prefijos, origenes: new Dictionary<string,Guid> { ["Carga 1 · fila 2"] = origen ?? Guid.Empty });
}

Probar("El histórico usa la fecha de detención, incluso si el folio indica otra quincena", () =>
{
    var bytes = Libro("BC/FF/004/01102026/0068", "Prueba", dos:true, fecha:new DateTime(2026,10,15));
    using var libro = new XLWorkbook(new MemoryStream(bytes));
    libro.Worksheet(1).Cell(3,1).Value = "SEMAR";
    libro.Worksheet(1).Cell(3,3).Value = new DateTime(2026,10,16,22,30,0);
    using var salida = new MemoryStream();
    libro.SaveAs(salida);
    var filas = LeerHistorico(salida.ToArray());
    Ver(filas[0].Periodo?.Id == 1 && filas[1].Periodo?.Id == 2 && filas[1].Institucion == "SEMAR", "Quincena o corporación incorrecta");
    Ver(filas.All(f => f.Resultado == "INTEGRADA"), "Rechazó una fila o asignó la quincena del folio");
    try { LeerHistorico(salida.ToArray(), 1); throw new Exception("No aplicó el límite del servidor"); }
    catch(FormatException) { }
});
Probar("El histórico conserva las referencias e informa por qué no se integran las filas incompletas", () =>
{
    var referencia = Guid.NewGuid();
    var origen = new OrigenHistorico("DEFENSA", "", "", null, "", "Prueba", "CDMX", "FF", referencia) { Motivo="Falta fecha", Origen="Carga 1 · fila 2" };
    var bytes = HistoricoExcel.Correcciones([origen]);
    using var libro = new XLWorkbook(new MemoryStream(bytes));
    Ver(libro.Worksheet(1).Cell(2,9).GetString() == origen.Motivo, "Falta el motivo");
    var fila = LeerHistorico(bytes,origen:referencia).Single();
    Ver(libro.Worksheet(1).Cell(2,8).GetString()=="2" && libro.Worksheet(1).Column(10).IsHidden,"Referencia ilegible");
    Ver(fila.Resultado == "INCOMPLETA" && fila.Periodo == null && fila.Registro == null &&
        fila.Original.Corrige == referencia, "Perdió la referencia o inventó fecha");
    var corregida = LeerHistorico(HistoricoExcel.Correcciones([origen with { Fecha = new DateTime(2026,10,1) }]),origen:referencia).Single();
    Ver(corregida.Resultado == "INTEGRADA" && corregida.Original.Corrige == referencia, "No pudo volver a cargar la corrección");
    var antigua = LeerHistorico(Libro("Folio", "Prueba", fecha:new DateTime(1900,1,1))).Single();
    Ver(antigua.Periodo == null && antigua.Resultado == "INCOMPLETA", "Asignó una quincena ficticia");
    var incompleta = LeerHistorico(Libro("Folio", "Prueba", entidad:"")).Single();
    Ver(incompleta.Resultado == "INCOMPLETA" && incompleta.Registro?.FolioRnd == "FOLIO", "Perdió la consulta de folio sin entidad");
    Ver(LeerHistorico(Libro("","SIN DATO")).Single().Registro == null, "Buscó una persona sin datos");
    Ver(LeerHistorico(Libro("BC/IA/004/01102026/0068","Prueba")).Single().Resultado == "EXCLUIDA", "Aceptó una falta administrativa");
});
Probar("El histórico distingue personas, días y corporaciones y omite detenciones ya localizadas", () =>
{
    var indice = new IndiceHistorico();
    var dia = new DateTime(2026,10,1);
    Ver(indice.Revisar("A",dia,"José","F","primero") == null, "Rechazó el primer registro");
    Ver(indice.Revisar("A",dia," JOSE ","OTRO","segundo") == "primero", "Duplicó el nombre en otra fila");
    Ver(indice.Revisar("A",dia,"OTRA PERSONA","F","tercero") == null, "Omitió un nombre distinto");
    Ver(indice.Revisar("B",dia,"José","F","cuarto") == null, "Mezcló dos corporaciones");
    Ver(indice.Revisar("A",dia.AddDays(1),"José","F","quinto") == null, "Mezcló dos días");
    Ver(indice.Revisar("A",dia,"","F","sexto") == "primero", "Duplicó un folio sin nombre");
    Ver(indice.Localizado("A","1","2","previa") == null && indice.Localizado("A","1","2","nueva") == "previa" &&
        indice.Localizado("B","1","2","otra") == null, "Cruce repetido o corporación incorrecta");
});
Probar("El resumen histórico distingue pendientes de RND y correcciones de origen", () =>
{
    var filas = LeerHistorico(Libro("", "Prueba", dos:true));
    filas[0].EstadoCruce = "LOCALIZADO";
    filas[0].Anotar("Entidad obtenida del folio.");
    Ver(!filas[0].TieneAviso, "Un ajuste automático se mostró como advertencia");
    filas[0].Marcar("INTEGRADA","El nombre coincide con otra fecha.");
    Ver(filas[0].TieneAviso, "Se ocultó la discrepancia junto con el ajuste");
    filas[0].EstadoCruce = "POR_REVISAR";
    filas[1].Marcar("INCOMPLETA","En corrección");
    filas[1].EstadoCruce = "LOCALIZADO";
    Ver(ResumenHistorico.Contar(filas) is {Total:2, PendientesRnd:1, Incompletos:1, Localizados:0}, "Contó como operativa una fila incompleta");
    var bytes = HistoricoExcel.Exportar(new(Guid.NewGuid(),1,1,"prueba.xlsx","",filas,[]));
    using(var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes)))
    using(var xml = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open())
    {
        var raiz = System.Xml.Linq.XElement.Load(xml);
        Ver(raiz.GetNamespaceOfPrefix("x14ac") != null, "Falta la declaración de compatibilidad de Excel.");
    }
    using var libro = new XLWorkbook(new MemoryStream(bytes));
    Ver(libro.Worksheet(1).Cell(2,4).GetDateTime() == new DateTime(2026,10,5) &&
        libro.Worksheet(1).AutoFilter.Range!.RowCount() == 3, "Faltan fechas o filtros en el previo");
    Ver(libro.Worksheet(1).Cell(2,15).GetString() == "Por revisar" && libro.Worksheet(1).Cell(3,12).GetString() == "Datos insuficientes",
        "El previo no refleja el cruce y la acción por fila");
});
Probar("El histórico exporta advertencias y permite validar la plantilla antes de confirmar", () =>
{
    var fila = LeerHistorico(Libro("Folio","Prueba",entidad:"")).Single();
    var ok = LeerHistorico(Libro("Otro","Prueba")).Single();
    ok.EstadoCruce = "LOCALIZADO";
    using var libro = new XLWorkbook(new MemoryStream(HistoricoExcel.Advertencias([fila,ok])));
    var hoja = libro.Worksheet(1);
    Ver(hoja.Tables.Single().Theme == XLTableTheme.None && hoja.Row(1).Height == 24 &&
        hoja.Range("A1:F1").Cells().All(c => c.Style.Fill.BackgroundColor == XLColor.FromHtml("#691C32") &&
            c.Style.Font.FontColor == XLColor.White && c.Style.Font.Bold), "El Excel de advertencias perdió el encabezado institucional.");
    Ver(hoja.LastRowUsed()!.RowNumber() == 2 && hoja.Name == "Validación" && hoja.Tables.Any() && hoja.Cell(2,3).GetString() == "Entidad de detención"
        && hoja.Cell(2,4).GetString() == "(vacío)", "Advertencia sin el campo o valor original.");
    Ver(LeerHistorico(HistoricoExcel.Correcciones([fila.Original with { Origen = "Carga 1 · fila 2" }]),origen:fila.Referencia).Single().Corrige == fila.Referencia,
        "No se pudo revalidar la plantilla.");
});
Probar("El previo conserva el número de serie de las fechas antiguas de Excel", () =>
{
    var filas = LeerHistorico(Libro("Folio","Prueba",fecha:new DateTime(1900,1,18)));
    var bytes = HistoricoExcel.Exportar(new(Guid.NewGuid(),1,1,"prueba.xlsx","",filas,[]));
    using var libro = new XLWorkbook(new MemoryStream(bytes));
    Ver(libro.Worksheet(1).Cell(2,4).GetDateTime() == new DateTime(1900,1,18), "La fecha cambió de día.");
});
Probar("El histórico deduce la entidad solo cuando está vacía y el folio es válido", () =>
{
    FilaHistorica Capturar(string folio, string entidad = "") =>
        LeerHistorico(Libro(folio,"Prueba",entidad:entidad),prefijos:new() { ["AS"] = (1,"Aguascalientes") }).Single();
    const string valido = "AS/FC/002/05102026/0016";
    var invisible = Capturar("\u2060" + valido);
    Ver(invisible.Original.Folio == "\u2060" + valido && invisible.Registro?.FolioRnd == valido
        && invisible.Registro.Entidad == 1 && invisible.Ajustes.Contains("invisibles"), "Se perdió el original o no se limpió el folio.");
    var fila = Capturar(valido);
    Ver(fila.Registro?.Entidad == 1 && fila.Resultado == "INTEGRADA" && fila.Original.Entidad == ""
        && fila.Ajustes.Contains("Aguascalientes"), "No conservó el origen y la entidad deducida.");
    Ver(Capturar(valido,"CDMX").Registro?.Entidad == 9, "Sobrescribió la entidad capturada.");
    Ver(Capturar(valido,"Ambigua").Resultado == "INCOMPLETA" && Capturar("AS/FC").Resultado == "INCOMPLETA"
        && Capturar("ZZ/FC/002/05102026/0016").Categoria == "Datos insuficientes", "Aceptó una entidad sin respaldo.");
    Ver(Capturar("AS/AI/002/05102026/0016").Resultado == "EXCLUIDA", "Integró una falta administrativa.");
});
Probar("Nombre exacto sin entidad admite otra fecha y conserva empates para revisión", () =>
{
    var solicitud = Solicitud(1,"Persona prueba",entidad:0);
    bool Encuentra(params CandidatoRnd[] opciones)
    {
        var asignacion = new AsignacionRnd([solicitud],reglasRnd);
        asignacion.PorNombreExacto(opciones,false);
        return asignacion.Localizados.ContainsKey(1);
    }
    var candidato = new CandidatoRnd("F1",solicitud.Nombre,diaRnd,9);
    Ver(Encuentra(candidato), "Falta coincidencia exacta");
    Ver(!Encuentra(candidato,candidato with {Folio="F2",Entidad=1}), "Asignó una entidad ambigua");
    Ver(Encuentra(candidato with {Fecha=diaRnd.AddMonths(1)}),
        "Se filtró el nombre exacto por fecha");
});
Probar("La carga ordinaria deduce la entidad vacía y verifica el alcance", () =>
{
    catalogo.Prefijos["CX"] = (9,"Ciudad de México");
    catalogo.Prefijos["MC"] = (15,"México");
    var bien = Leer(Libro("CX/FC/004/05102026/0068","Prueba",entidad:""),usuario,catalogo);
    Ver(bien.Registros.Single().Entidad == 9, "No dedujo la entidad");
    Ver(Leer(Libro("MC/FC/004/05102026/0068","Prueba",entidad:""),usuario,catalogo).Errores.Any(),
        "Permitió una entidad ajena");
});
Probar("FGR tiene 19 campos propios, listas y no admite la plantilla estatal", () =>
{
    var fecha = new DateTime(2026,11,1);
    var fila = new FilaInformePr { IdRegistro=1,PeriodoInicio=fecha,PeriodoFin=fecha.AddDays(14),FechaDetencion=fecha };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear([fila],[],acumulada:true,federal:true)));
    var hoja = libro.Worksheet("Seguimiento");
    Ver(hoja.Cell(2,11).GetString()=="NOMBRE EN FGR" && hoja.Cell(2,29).GetString()=="COMENTARIOS","Faltan campos federales.");
    Ver(hoja.Column(42).IsHidden && hoja.Column(43).IsHidden,"Referencias visibles");
    VerColor(hoja.Cell(2,11),"#22594D");
    VerColor(hoja.Cell(2,30),"#785C36");
    hoja.Cell(3,12).Value="No";
    Ver(ValidacionFiscalia.Revisar(libro,[fila],[],acumulada:true).Errores.Any(),"La plantilla federal pasó como estatal.");
    using var estatal = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear([fila],[],acumulada:true)));
    Ver(ValidacionFiscalia.Revisar(estatal,[fila],[],acumulada:true,federal:true).Errores.Any(),"Aceptó plantilla estatal como federal.");
});
Probar("FGR distingue tipos de incompetencia y rechaza una respuesta ambigua", () =>
{
    var fecha = new DateTime(2026,11,1);
    var fila = new FilaInformePr { IdRegistro=1,PeriodoInicio=fecha,PeriodoFin=fecha.AddDays(14),FechaDetencion=fecha };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear([fila],[],acumulada:true,federal:true)));
    var celda = libro.Worksheet(1).Cell(3,12);
    foreach(var respuesta in new[]{"NO, INCOMPETENCIA DE FUERO","No, incompetencia interna","No"})
    {
        celda.Value=respuesta;
        var v=ValidacionFiscalia.Revisar(libro,[fila],[],acumulada:true,federal:true);
        Ver(v.Errores.Count==0 && v.NoRecibidos==1,"Rechazó respuesta válida de FGR.");
    }
    celda.Value="Incompetencia";
    Ver(ValidacionFiscalia.Revisar(libro,[fila],[],acumulada:true,federal:true).Errores.Any(e=>e.Fila==3),"Aceptó incompetencia ambigua.");
});
Probar("FGR valida la fecha de cumplimiento y conserva la bandera de edición", () =>
{
    var fecha = new DateTime(2026,11,1);
    var fila = new FilaInformePr { IdRegistro=1,PeriodoInicio=fecha,PeriodoFin=fecha.AddDays(14),FechaDetencion=fecha,
        VersionFiscalia=17, RespuestaFiscalia="""{"RECIBIDO POR FISCALÍA":"Sí","LIBERTAD MINISTERIAL":"No","AUDIENCIA INICIAL":"Pendiente de celebrarse"}""" };
    using var libro = new XLWorkbook(new MemoryStream(PlantillaFiscaliaService.Crear([fila],[],acumulada:true,federal:true)));
    var hoja=libro.Worksheet(1);
    hoja.Cell(3,22).Value="Sí";
    hoja.Cell(3,23).Value="DIFERIDO";
    hoja.Cell(3,24).Value="31/02/2026";
    ValidacionFiscalia Revisar(bool editar) => ValidacionFiscalia.Revisar(libro,[fila],[],acumulada:true,actualizaciones:editar,federal:true);
    Ver(Revisar(true).Errores.Any(e=>e.Campo=="FECHA DE CUMPLIMIENTO MASC"),"Aceptó fecha inválida.");
    hoja.Cell(3,24).Value=fecha;
    Ver(Revisar(false).Errores.Any(),"Permitió editar sin autorización.");
    Ver(Revisar(true).Errores.Count==0,"Rechazó fecha de Excel.");
    fila.VersionFiscalia=18;
    Ver(Revisar(true).Errores.Any(),"Aceptó una versión vencida.");
});
Environment.ExitCode = fallos == 0 ? 0 : 1;
