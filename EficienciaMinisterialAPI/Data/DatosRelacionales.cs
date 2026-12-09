using System.Data;
using Dapper;
using EficienciaMinisterialAPI.Models;
using Microsoft.Data.SqlClient;

namespace EficienciaMinisterialAPI.Data;

internal static class DatosRelacionales
{
    // Proyecciones de transporte para las interfaces existentes. La fuente son tablas relacionales.
    internal const string CoincidenciasRnd = """
        (SELECT m.folio AS Folio, m.id_detenido AS IdDetenido, m.id_detencion AS IdDetencion, m.id_puesta AS IdPuesta, m.nombre_pr AS NombrePr, m.nombre_mp AS NombreMp, m.fecha_detencion AS FechaDetencion, m.entidad AS Entidad, m.fiscalia AS Fiscalia, m.fuero AS Fuero, m.metodo AS Metodo, m.municipio AS Municipio, m.autoridad AS Autoridad, m.motivo AS Motivo, m.tipo AS Tipo, m.edad AS Edad, m.fecha_nacimiento AS FechaNacimiento, m.sexo AS Sexo, m.nacionalidad AS Nacionalidad, m.delito AS Delito,
            JSON_QUERY(COALESCE((SELECT N'[' + STRING_AGG(N'"' + STRING_ESCAPE(i.institucion, 'json') + N'"', N',')
                WITHIN GROUP (ORDER BY i.orden) + N']'
                FROM primer_respondiente.coincidencia_rnd_institucion i
                WHERE i.registro=m.registro AND i.coincidencia=m.orden), N'[]')) AS Instituciones
         FROM primer_respondiente.coincidencia_rnd m WHERE m.registro=r.id
         ORDER BY m.orden FOR JSON PATH)
        """;

    internal const string EntidadesEntregaFiscalia = """
        (SELECT STRING_AGG(CONVERT(nvarchar(max), entidades.nombre), N', ')
            WITHIN GROUP (ORDER BY entidades.nombre)
         FROM (SELECT DISTINCT n.nombre FROM fiscalia.respuesta s
               JOIN primer_respondiente.registro r ON r.id=s.registro
               JOIN catalogo.entidad n ON n.id=r.entidad WHERE s.entrega=e.id) entidades)
        """;

    internal const string RespuestaFiscalia = """
        (SELECT CASE s.recibido_por_fiscalia WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [RECIBIDO POR FISCALÍA],
            CASE s.libertad_ministerial WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [LIBERTAD MINISTERIAL],
            s.motivo_libertad AS [MOTIVO LIBERTAD],
            CASE s.audiencia_inicial WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [AUDIENCIA INICIAL],
            CASE s.detencion_legal WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [DETENCIÓN LEGAL],
            s.motivo_detencion_ilegal AS [MOTIVO DETENCIÓN ILEGAL],
            CASE s.vinculacion_proceso WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [VINCULACIÓN A PROCESO],
            s.motivo_no_vinculacion AS [MOTIVO NO VINCULACIÓN],
            CASE s.prision_preventiva WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [PRISIÓN PREVENTIVA],
            (SELECT STRING_AGG(CONVERT(nvarchar(max), rm.medida), N'; ') WITHIN GROUP (ORDER BY rm.orden) FROM fiscalia.respuesta_medida rm WHERE rm.entrega=s.entrega AND rm.registro=s.registro) AS [MEDIDA CAUTELAR],
            CASE s.masc WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [MASC],
            CASE s.procedimiento_abreviado WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [PROCEDIMIENTO ABREVIADO],
            CASE s.inicio_juicio_oral WHEN 1 THEN N'Sí' WHEN 0 THEN N'No' END AS [INICIO DE JUICIO ORAL],
            s.situacion_conclusion AS [SITUACIÓN O CONCLUSIÓN DEL PROCESO],
            s.comentarios AS [COMENTARIOS]
         FOR JSON PATH, WITHOUT_ARRAY_WRAPPER)
        """;

    internal static async Task InvalidarRespuestasFiscaliaAsync(SqlConnection db,
        System.Data.Common.DbTransaction tx, string registrosAfectados, object parametros, string motivo)
    {
        var sql = $"""
            DECLARE @invalidadas TABLE(entrega bigint NOT NULL, registro bigint NOT NULL);
            UPDATE s SET vigente=0
            OUTPUT deleted.entrega,deleted.registro INTO @invalidadas
            FROM fiscalia.respuesta s
            JOIN ({registrosAfectados}) a ON a.id=s.registro
            WHERE s.vigente=1;
            INSERT fiscalia.aviso_recarga(entrega,registro,motivo)
            SELECT entrega,registro,@motivo FROM @invalidadas;
            """;
        var valores = new DynamicParameters(parametros);
        valores.Add("motivo", motivo);
        await db.ExecuteAsync(sql, valores, tx);
    }

    internal static async Task GuardarCrucesAsync(SqlConnection db, SqlTransaction tx,
        IEnumerable<(long Registro, List<CoincidenciaRnd> Cruces)> registros)
    {
        using var cruces = new DataTable();
        using var instituciones = new DataTable();
        cruces.Columns.Add("registro", typeof(long));
        cruces.Columns.Add("orden", typeof(int));
        string[] columnas = ["folio", "id_detenido", "id_detencion", "id_puesta", "nombre_pr", "nombre_mp", "fecha_detencion", "entidad", "fiscalia", "fuero", "metodo", "municipio", "autoridad", "motivo", "tipo", "edad", "fecha_nacimiento", "sexo", "nacionalidad", "delito"];
        Type[] tipos = [typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(DateTime), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string), typeof(DateTime), typeof(string), typeof(string), typeof(string)];
        for(var i = 0; i < columnas.Length; i++) cruces.Columns.Add(columnas[i], tipos[i]);

        instituciones.Columns.Add("registro", typeof(long));
        instituciones.Columns.Add("coincidencia", typeof(int));
        instituciones.Columns.Add("orden", typeof(int));
        instituciones.Columns.Add("institucion", typeof(string));
        foreach(var (registro, coincidencias) in registros)
        {
            for(var i = 0; i < coincidencias.Count; i++)
            {
                var c = coincidencias[i];
                cruces.Rows.Add(registro, i + 1, c.Folio, c.IdDetenido, c.IdDetencion, c.IdPuesta, c.NombrePr, c.NombreMp, c.FechaDetencion, c.Entidad, c.Fiscalia, c.Fuero, c.Metodo, c.Municipio, c.Autoridad, c.Motivo, c.Tipo, c.Edad, c.FechaNacimiento, c.Sexo, c.Nacionalidad, c.Delito);
                for(var j = 0; j < c.Instituciones.Length; j++)
                    instituciones.Rows.Add(registro, i + 1, j + 1, c.Instituciones[j]);
            }
        }
        await CopiarAsync(db, tx, cruces, "primer_respondiente.coincidencia_rnd");
        await CopiarAsync(db, tx, instituciones, "primer_respondiente.coincidencia_rnd_institucion");
    }

    internal static async Task CopiarAsync(SqlConnection db, SqlTransaction tx, DataTable datos, string destino)
    {
        if(datos.Rows.Count == 0) return;
        using var copia = new SqlBulkCopy(db, SqlBulkCopyOptions.CheckConstraints, tx)
        {
            DestinationTableName = destino
        };
        foreach(DataColumn columna in datos.Columns)
            copia.ColumnMappings.Add(columna.ColumnName, columna.ColumnName);
        await copia.WriteToServerAsync(datos);
    }
}
