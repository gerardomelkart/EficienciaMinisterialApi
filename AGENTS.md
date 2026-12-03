# Eficiencia Ministerial API

- Mantén la autorización por rol, acceso, entidad y corporación en la API. Los catálogos y las reglas de negocio usan la base correspondiente al ambiente.
- RND y RND_FA son fuentes de solo lectura. Los informes usan el resultado del cruce guardado en Eficiencia Ministerial.
- Genera Excel y PDF al vuelo. Configura conexiones y secretos fuera del repositorio.
- Para cambios en reglas, ejecuta `dotnet run --file verificaciones/Reglas.cs`. Antes de publicar, registra los commits, el ambiente, el SQL aplicado y el resultado de la prueba en [la ficha de continuidad](docs/continuidad.md).
