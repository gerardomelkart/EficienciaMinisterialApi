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
