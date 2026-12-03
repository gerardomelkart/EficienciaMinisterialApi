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
