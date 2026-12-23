# Eficiencia Ministerial — Ficha de continuidad

Revisión del 3 de diciembre de 2026.

| Repositorio | Base de la revisión en main |
| --- | --- |
| [API](https://github.com/gerardomelkart/EficienciaMinisterialApi) | `ef68448` |
| [Frontend](https://github.com/gerardomelkart/PrimerRespondienteFront) | `8c59ce8` |
| [Base de datos](https://github.com/gerardomelkart/EficienciaMinisterialBD) | `10f96ac` |

## QA

Se reportó el envío a QA. Falta registrar los commits instalados, la instancia y base utilizadas, el SQL aplicado y la prueba de Fiscalía en ese ambiente. Las referencias de la tabla son de código fuente.

Prueba de regresión de Fiscalía. Con dos avisos en quincenas distintas, descarga una plantilla, vuelve a entrar a la vista y selecciona esa quincena. Debe permitir cargar el Excel y ofrecer su descarga nuevamente. La otra quincena conserva su aviso. Si se genera una nueva revisión de la primera quincena, debe mostrarse el aviso y pedirse la descarga vigente.

## Pendientes de definición del área

- Confirmar el criterio de conteo del Tablero Presidencial.
- Definir Duplicado base ORI, Adscripción y la última columna sin encabezado del reporte Detenciones.
- Confirmar la fuente de Delito detención. Esa columna se entrega vacía mientras se define.

## Publicación

Consulta la [configuración de entornos](configuracion-entornos.md). El script 015 de BD reinicia datos de DEV y se excluye de la publicación rutinaria. En cada entrega registra fecha, ambiente, commits por repositorio, SQL aplicado y resultado de la prueba.

## Fiscalía acumulada

- Aplicar el script 016 de EficienciaMinisterialBD sobre el esquema relacional existente antes de publicar API y frontend juntos. El script conserva las respuestas y acuses anteriores y cierra las reaperturas de Fiscalía preexistentes.
- La plantilla junta pendientes sin límite de año y respuestas vigentes del año de la carga de origen en Ciudad de México, dentro del ámbito autorizado. Las filas nuevas en blanco se pueden entregar en otra carga.
- En Reaperturas, el superusuario controla la bandera global de actualizaciones de Fiscalía. Inicia apagada. La API comprueba la bandera y la versión al confirmar. Cada envío genera un acuse de las respuestas procesadas.
- En QA, probar un pendiente de un año previo, una respuesta vigente del año actual, dos filas nuevas de las cuales solo una se contesta, cierre de la bandera entre validación y confirmación y rechazo de un Excel con una versión desactualizada. Repetir con Fiscalía estatal y nacional.

## Recarga de Fiscalía por registro

Aplicar el script 017 después del 016 antes de publicar API y frontend. Las reaperturas de Primer Respondiente invalidan las respuestas vigentes ligadas a la carga reabierta. Pendientes RND invalida una respuesta vigente únicamente si cambian los datos de la detención o sus coincidencias. Las versiones anteriores se conservan como historial y se excluyen de las respuestas vigentes.

La notificación se muestra en el acceso de Fiscalía que registró la respuesta. Las filas aparecen sin respuestas precargadas y se pueden capturar con la bandera de actualizaciones apagada. La reapertura de Primer Respondiente requiere confirmar la carga corregida antes de que sus filas vuelvan a estar disponibles para Fiscalía.

## Cruce metodológico RND · 11 de diciembre de 2026

La carga inicial y Pendientes RND comparten el cruce por folio, nombre exacto, similitud ortográfica y fonética. Las coincidencias ambiguas quedan por revisar. El reporte distingue el folio informado del localizado y conserva la fecha reportada.

Para desplegar, aplicar primero el script 018 en la base de Eficiencia Ministerial (BD 5763cae), publicar esta versión de la API y después el frontend b2afaf3. DBBridge mantiene su versión actual.

Validación local con datos ficticios en SQL Server 2022: 55 verificaciones de reglas y 15 comprobaciones de integración, incluidas confirmación de pendientes, acuse previo, folios compartidos y vista previa desactualizada. Angular compiló con una advertencia de tamaño. Pendientes para QA: aplicar 018 y contrastar una quincena con los resultados del área en R, revisando diferencias por registro y tiempos con volumen real.

## Reintentos de Pendientes RND · 14 de diciembre de 2026

API sobre 9e04531. La carga inicial y el reintento comparan primero todos los candidatos del mismo nivel. Si el mejor folio está ocupado por otra detención o hay empate, la fila queda por revisar. Un folio nuevo con mejor coincidencia sigue siendo elegible.

Por ajuste al paso 2 de la nota del 11 de diciembre, el nombre exacto requiere la misma entidad de detención según el catálogo y sus alias. Una fecha distinta genera advertencia. Cuando el nombre solo aparece fuera de la entidad, se comprueba RND_FA en la entidad reportada antes de dejar la fila por revisar. Se conserva la prioridad del folio explícito.

Prueba local sobre SQL Server 2022 con datos ficticios y el esquema hasta 018. Pasaron 59 verificaciones de reglas, además de las pruebas con y sin índices, homónimos, faltas administrativas y confirmación de pendientes. En el escenario de 1,969 registros, los 422 pendientes se conservaron al reintentar y al editar un nombre que solo coincidía en otra entidad. Una nueva coincidencia en la entidad correcta dejó 421.

Publicar solo la API. Sin SQL adicional. En QA verificar con una carga nueva y el mismo corte de RND. Las entregas confirmadas conservan sus resultados históricos.

## Captura y correcciones de Pendientes RND · 14 de diciembre de 2026

API sobre 70ae49d. Desplegar en este orden. Aplicar `scripts/019_datos_originales_pendientes_rnd.sql` de BD 0ae2bca en Eficiencia Ministerial con 018 instalado, actualizar la API y publicar el frontend c8ad099. Sin cambios en DBBridge. No se aplicó SQL en QA ni producción.

El Excel de pendientes admite correcciones de folio, nombre, fecha y entidad de detención dentro del acceso seleccionado. La vista previa usa esos datos y la confirmación los guarda aun si la fila queda pendiente. El nombre, la fecha y la entidad de la carga inicial se conservan por separado de los datos vigentes y de la coincidencia RND. Para registros anteriores a 019 se conserva el valor disponible antes del primer reintento confirmado con la API nueva. No se reconstruyen ediciones anteriores.

Pruebas locales con SQL Server 2022 y datos ficticios. Pasaron 60 verificaciones de reglas y las dos pruebas de integración, incluida la repetición de 019. De 1,969 registros quedaron 422 pendientes tras editar un nombre que solo coincidía en otra entidad. Al corregir la entidad quedaron 421 con advertencia por fecha. Con fecha coincidente se quitó la advertencia. Se comprobó la separación de valores después de tres confirmaciones, el acceso estatal, la plantilla de Fiscalía de destino, el reporte y la coincidencia de entidades y totales entre acuse previo y definitivo.

Angular compiló con aviso de tamaño inicial (848.98 kB frente a 750 kB). El ejecutor de verificaciones de .NET notificó NU1903 para Microsoft.DotNet.ILCompiler 10.0.0. En QA repetir con el mismo corte de RND y verificar los permisos de la entidad de origen y de la corregida.

## Restablecimiento de contraseña · 14 de diciembre de 2026

API sobre 1501131 y frontend a7254a0. Actualizar primero la API. Se reutilizan las columnas de la migración 007, sin SQL adicional. El superusuario puede asignar una contraseña temporal a otra cuenta al editarla. El restablecimiento queda en bitácora, invalida las sesiones y exige cambio al ingresar. La exención del superusuario aplica solo a credenciales iniciales de versión cero.

Pasaron 60 verificaciones de reglas y una prueba local con cuenta ficticia en SQL Server 2022 que cubrió edición sin contraseña, confirmación distinta, restablecimiento, versión de credenciales y cambio definitivo. Angular compiló con aviso de tamaño. El ejecutor de pruebas mostró NU1903 para Microsoft.DotNet.ILCompiler 10.0.0. Pendiente de despliegue y prueba en QA.

## Consulta por módulo · 14 de diciembre de 2026

API sobre 6eab833. Aplicar primero el script 020 de BD 4063637 en Eficiencia Ministerial. Publicar la API y el frontend ac7279b y volver a iniciar sesión. Verificar los permisos migrados en QA. Las consultas sin institución se asignan a ambos módulos, las de corporación a Primer Respondiente y las de fiscalía a Fiscalía. Federal corresponde al alcance nacional, local requiere entidad. El reporte completo y el tablero presidencial se habilitan para consulta de Fiscalía y de ambos módulos. Detenciones y el informe de Primer Respondiente requieren consulta de Primer Respondiente o ambos.

Pasaron 61 verificaciones y una prueba local en SQL Server con datos ficticios para migración repetida, alta, selección de acceso, historial, edición y listado. Angular compiló con aviso de tamaño inicial. Se probó el formulario en Chromium con respuestas simuladas y se revisó el ancho móvil. Sin despliegue en QA ni producción.

## 2026-12-15 · Formatos de Primer Respondiente

API sobre f6cb923, frontend 98af784. La carga inicial admite XLSX, XLSM, XLS y CSV. CSV requiere las siete columnas de la plantilla, coma o punto y coma, UTF-8 o Windows-1252 y fecha día/mes/año o ISO. Las macros no se ejecutan. Pendientes RND y Fiscalía conservan sus formatos.

Sin SQL ni cambios en DBBridge. Restaurar NuGet para NPOI y desplegar API y frontend juntos. Pruebas locales sintéticas con 65 verificaciones correctas y compilación Angular correcta con advertencia de tamaño. Pendiente comprobar selección, arrastre y confirmación en QA.

## 2026-12-15 · Aportaciones de Primer Respondiente

API sobre c8701c3, BD 1f9208a y frontend f582da9. Ejecutar scripts/021_aportaciones_quincenales.sql después de 020 antes de desplegar. Solo aplicado a SQL Server local aislado con datos sintéticos. No se cambió DBBridge.

Se suman registros al mismo folio con consentimiento explícito. Omitir con aviso los repetidos de la misma entrega y mantener el bloqueo de duplicados de otros periodos. Una reapertura autoriza sustituir toda la entrega. La ventana de captura, pendientes RND y reapertura comprende las quincenas iniciadas del año actual y anterior en México. Se conserva el histórico de consulta y de pendientes de Fiscalía.

66 verificaciones correctas. SQL local con quincena de 2025 marcada cerrada, migración repetida, previa acumulada, consentimiento, conservación de ID y folio, omisión de repetidos, rechazo de vista obsoleta y doble confirmación, reposición completa. Compilación Angular correcta con advertencia de tamaño. Pendiente QA con archivos reales y seguimiento de Fiscalía.

## 2026-12-15 · Publicación de la API para Linux

Corrección sobre c00fc26. La actualización de NPOI e ImageSharp bloqueaba la publicación de QA. Sustituir el lector binario por ExcelDataReader y OpenMcdf. La lectura de XLS comprueba fórmulas en la hoja de captura e incluye Windows-1252. Los dos ejemplos sintéticos de verificaciones/ejemplos contienen datos ficticios y una fórmula de prueba en D2 del segundo libro.

Verificación local con .NET 10, publicación Release linux-x64 autocontenida y 66 pruebas correctas. Sin cambios en SQL, frontend o DBBridge. Pendiente desplegar en QA.

## 2026-12-16 · Excel previo de Primer Respondiente

API sobre b4f1e5f y frontend 50756b5. Sin migración adicional sobre 021. El Excel se genera en memoria con los cruces de la validación y distingue filas nuevas y confirmadas. Descartar requiere una acción expresa del titular. Elimina registros y cruces del borrador, conserva metadatos inactivos y bitácora. Volver a resultados permite continuar revisando.

67 pruebas locales correctas y comprobaciones en SQL Server aislado con datos ficticios para carga inicial, ampliación, cruce, permisos, descarte y protección de confirmadas. Angular compiló con aviso de tamaño. Pendiente verificación en QA.

API sobre 95c0e0a. El Excel previo de Primer Respondiente solo inmoviliza las dos filas de encabezado. Origen y Fila se desplazan con las demás columnas. Pasaron 67 pruebas locales. Sin cambios de SQL ni frontend. Pendiente verificar en QA.

## 2026-12-18 · Carga histórica de Primer Respondiente

API sobre `9669a4c`, base de datos `0718652` y frontend `64b7c48`. Aplicar `scripts/022_carga_historica.sql` de EficienciaMinisterialBD después de 021 en cada ambiente, antes de publicar la API y el frontend. Sin cambios en DBBridge. La función inicia desactivada y se habilita en **Administración de cargas** con un acceso de superusuario.

El histórico admite la hoja PLANTILLA de siete columnas en .xlsx y el Excel de correcciones con referencia y motivo. La fecha de detención determina la quincena dentro del calendario operativo. Se cruza por quincena con RND y RND_FA. Las filas sin fecha válida o entidad solo permiten una consulta de folio como referencia. El previo muestra totales y acciones antes de confirmar. El archivo original no se almacena. Un proceso por instancia conserva el previo durante una hora y se pierde al reiniciar. Si se usan varias instancias, el usuario necesita afinidad a la misma instancia para revisar y confirmar el previo.

Cada confirmación conserva el origen, crea o amplía entregas sin sustituir las respuestas de Fiscalía y aparta las filas incompletas para su corrección. Revisar en QA el reparto por corporación y quincena, los duplicados, la plantilla de Fiscalía, el acuse acumulado y los registros por corregir antes de repetir en producción.

Comprobaciones locales con .NET 10 y 71 pruebas correctas, publicación autocontenida para Linux x64 y compilación de Angular con advertencia por tamaño del paquete inicial. SQL Server aislado con datos ficticios para repetición de 022, titularidad, descarte, cruce, ampliación, correcciones, permisos y 66 267 registros de prueba. Navegador con API simulada para controles y descarga. El Excel recibido se leyó en memoria para revisar estructura y catálogos, sin cargarlo en SQL ni cruzarlo con fuentes reales. No se ha desplegado en QA ni en producción.

## 2026-12-18 · Rendimiento del cruce histórico

Sobre API 8930ec4, las consultas de RND y RND_FA se agrupan por trimestre. Cada quincena mantiene sus reservas, límites de fecha y resolución de coincidencias. Se conserva la separación de filas incompletas y el orden de deduplicación. El progreso indica la etapa del cruce.

En SQL Server local con datos ficticios, el tiempo hasta el previo pasó de 140.515 a 23.104 segundos para 66 267 filas en 36 quincenas. La comparación fila por fila coincidió también en otra prueba de 660 filas con 36 coincidencias fonéticas. Pasaron 73 pruebas con dotnet run --file verificaciones/Reglas.cs. Falta medir con fuentes reales en QA.

Publicar únicamente la API después de confirmar o descartar los previos activos en memoria. Se mantienen frontend 64b7c48, BD 0718652 y script 022, sin migración adicional ni cambios en DBBridge. Sin despliegue en QA ni producción.

## 2026-12-18 · Detalle de la carga histórica

API sobre e14ec68, frontend 1a87a76 y BD 000c0c4. Aplicar scripts/023_equivalencias_entidades.sql después de 022. El catálogo de equivalencias es compartido por las cargas que permiten alias. El detalle paginado y los libros se generan desde el previo de su titular. Las referencias de la plantilla se generan en el previo y se guardan al confirmar. Descartar la plantilla si se descarta el previo.

Pruebas locales con 74 reglas, publicación Linux x64, SQL Server aislado con repetición del script 023, 66 267 filas ficticias, descargas y vínculo de corrección. Angular compiló con advertencia de tamaño inicial. En Chromium se probaron tarjetas, paginación, filtro de corporación y descargas con API simulada. Sin despliegue en QA o producción. Antes de reiniciar resolver los previos en memoria. En QA validar los totales tras aplicar los alias y subir una corrección después de confirmar.

## 2026-12-18 · Salida de la revisión histórica

Sobre API c12803c y frontend fee3af2. El previo se renueva cada dos minutos con sesión vigente. POST api/historico/{id}/mantener verifica titular y versión. Sin renovación, la API libera el previo tras 15 minutos. Al abandonar la revisión se solicita el descarte, excepto durante la confirmación. El cierre de sesión y la duración del token se conservan.

Pruebas locales de renovación y rechazo de otro identificador en SQL Server aislado. Angular compiló con aviso por tamaño inicial. Chromium con API simulada para cancelar y aceptar la salida. Sin SQL adicional ni despliegue en QA o producción. Publicar la API antes del frontend y resolver antes los previos en memoria.

## 2026-12-18 · Descargas históricas

API sobre 840b564. Se conservan las declaraciones XML del previo y las fechas de enero y febrero de 1900 en la exportación. Advertencias reutiliza el Excel de validación regular y mantiene categoría, corporación y año en el detalle y el resultado. Pasaron 75 pruebas locales con .NET 10. Sin SQL ni cambios de frontend. Sin despliegue en QA o producción. Comprobar ambas descargas en Excel de escritorio al publicar.

## 2026-12-18 · Entidad del histórico (base 34b192c4b914fb56614a636bbcdfe39a1acc46f3)

Aplicar 024_prefijo_cdmx.sql después de 023. Solo se completa una entidad vacía con un prefijo inequívoco del catálogo y se conserva el original. No localizados identifica filas incompletas y se distingue de Pendientes RND. Pruebas locales con 76 verificaciones, SQL aislado y lectura de 66,267 filas. Pendiente validar en QA con RND.

## 2026-12-20 · Recuperación de datos históricos

Bases API b6a73a8, BD 3f1a9c3 y front 72f7916. Ejecutar 025_equivalencias_historico.sql después de 024. Probado dos veces en SQL Server aislado con datos ficticios, incluida confirmación. La entidad sin folio exige nombre y día exactos con resultado único. La fecha requiere un folio localizado y quincena habilitada. Fuero válido de origen, luego RND y finalmente equivalencias históricas. Los originales se conservan. Pasaron 77 verificaciones, compilación Angular y prueba local de filtros y descargas simuladas. Falta medir el cruce completo en QA.

## 2026-12-22 · Folios históricos (base 5d7f30c)

Sin migración adicional a 025. SQL Server aislado reprodujo 2627 con variantes de un folio que difieren por U+2060 en la clave anterior. El archivo completo pasó antes y después con RND simulado, por lo que falta confirmar la causa en QA. Pasaron la prueba de variantes, lectura y cruce local de 66,267 filas sin confirmar, y 77 verificaciones. Se registran códigos SQL sin datos de la detención.

## 2026-12-22 · Entidad y correcciones históricas

Bases API 80fe0df, Front c205731 y BD a250a5e. Ejecutar 026_numero_carga_historica.sql después de 025 antes de actualizar API y Front. El usuario SQL de la API requiere acceso para obtener el siguiente número de la secuencia. Se aceptan plantillas anteriores. La entidad vacía se deduce del folio en los tres flujos. En RND normal el nombre exacto usa la ventana de inserción, sin exigir la misma fecha de detención ni entidad. Se mantienen los filtros del cruce aproximado y fonético.

Pruebas locales con 78 verificaciones correctas. SQL Server aislado con datos sintéticos, migración repetida y corrección por carga y fila. Compilación Angular con dependencias existentes y aviso de tamaño. Navegación con API simulada. Pendiente validar en QA con el histórico real.

## 2026-12-22 · Fila original y advertencias

Bases API cf380bf y Front be882a8. Sin cambios SQL adicionales a 026. La plantilla de correcciones muestra el número de fila y conserva la referencia en una columna oculta dentro del filtro. Se aceptan ambos formatos anteriores. Los ajustes automáticos se consultan en el previo. Se conservan las discrepancias, pendientes y exclusiones. La carga ordinaria espera el resultado del cruce antes de avisar por un folio. Pendientes RND y Fiscalía conservan sus validaciones. Pruebas locales de reglas 78/78 y compilación Angular con aviso de tamaño. Pendiente validación en QA.

## 2026-12-22 · Colores de advertencias

Base API 7a494bf. Encabezado compartido con Datos insuficientes en advertencias históricas y resultados de validación. Se conserva la tabla sin tema predeterminado. Verificaciones locales 78/78 incluyendo lectura de estilos del Excel generado. Sin cambios de BD ni Front. Pendiente publicación en QA.

## 2026-12-22 · Estilo general de Excel

Base API 089eb90. EstiloExcel centraliza los colores de encabezados, bandas y captura de todas las descargas. Sin cambios de Front ni SQL. Verificaciones locales 78/78 con lectura de colores de informes, descargas, errores y plantilla de Fiscalía. Pendiente revisión visual en QA.

## 2026-12-23 · Históricos de fiscalías y asignación por autoridad del RND

Base API 56670f5, BD 91afcc1 y front dfe537d. Migración 027_seguimiento_fiscalias.sql después de 026. Aplicada dos veces en SQL Server local de pruebas. Revisar antes las entregas antiguas sin entidad, que pasan al seguimiento federal. La API requiere ejecutar fiscalia.asignar_destinos. Coordinar la migración con la nueva versión de la API y el front.

El superusuario habilita Carga histórica y abre Histórico de Fiscalías. Procesar cada fuente por separado, primero el ZIP estatal de 32 libros y luego el acumulado nacional de la FGR de noviembre. El previo valida folio RND, número de detenido y número de detención contra Primer Respondiente confirmado. Las filas sin vínculo unívoco, repetidas o con otra entidad estatal se detallan y se excluyen. Las pendientes conservan el seguimiento disponible. Los datos parciales sin respuesta de recepción quedan para completar en la plantilla. La revisión en Excel permite auditar cada fila original. Las fechas inválidas de cumplimiento se advierten y quedan vacías.

En Reaperturas y permisos, Revisar cambios en RND consulta el último corte de solo lectura. La autoridad nueva agrega un seguimiento sin eliminar el anterior. Una incompetencia de fuero federal habilita el estatal. Cada fiscalía conserva su respuesta y su acuse. Se mantiene la autorización para editar respuestas vigentes y la invalidación por cambios de Primer Respondiente. El reporte completo permite distinguir ambos seguimientos.

Pruebas locales con datos de ensayo en SQL Server, 26 comprobaciones de integración, 81 reglas, publicación para Linux y compilación Angular con advertencia de tamaño inicial. Comprobación visual en escritorio y móvil con respuestas simuladas. La lectura de los archivos de referencia encontró 45,545 filas estatales y 8,802 federales. Falta validar en QA cuántas se enlazan con los registros confirmados del ambiente. Sin ejecución en QA, producción ni cambios a DBBridge.
