# SyncPlay: shared transcode job & relative subtitle resync

Esta guía documenta el diseño implementado en las tareas T3.3 (transcode compartido) y T3.4/SyncPlay
resync (desviación de subtítulos), así como sus límites conocidos. Está escrita para futuros
mantenedores: todos los nombres, firmas y rutas citados existen en el código.

## 1. Problema y causa raíz

Antes de este cambio, `Jellyfin.Api/Helpers/StreamingHelpers.cs` derivaba la ruta de salida del
transcode (`GetOutputFilePath`) de un hash (MD5) que incluía el `deviceId` y el `playSessionId` del
cliente. Como cada cliente de SyncPlay reproduce con su propio dispositivo y sesión de reproducción,
cada uno generaba **su propio proceso FFmpeg**, aunque todos pidieran exactamente el mismo flujo.

SyncPlay solo sincroniza **estado** (play/pause/seek) entre clientes y, por diseño, no toca el
pipeline de media. Eso es correcto y **no se cambió**: la sincronización de reproducción sigue
viviendo en `Emby.Server.Implementations/SyncPlay/` sin relación con el transcode.

## 2. Cómo funciona ahora

### 2.1 Clave de reutilización: `StreamingHelpers.ComputeShareKey`

`Jellyfin.Api/Helpers/StreamingHelpers.cs`:

```csharp
internal static string ComputeShareKey(
    StreamState state,
    string outputFileExtension,
    bool sharedJobsEnabled,
    string? deviceId = null,
    string? playSessionId = null)
```

Cuando `sharedJobsEnabled` (feature flag `EncodingOptions.EnableSharedTranscodeJob`) está **activo**,
la clave MD5 captura todo lo que cambia el medio producido y **excluye** los identificadores de
cliente:

| Parte de la clave | Origen |
|---|---|
| Fuente | `state.MediaPath` |
| Perfil relevante | `state.UserAgent` (modela segmentos, canales y bitrate de audio) |
| Contenedor / extensión | `state.OutputContainer`, `outputFileExtension` |
| Stream de video | `state.VideoStream?.Index` |
| Stream de audio | `request.AudioStreamIndex` + `state.AudioStream?.Index` |
| Stream de subtítulo | `request.SubtitleStreamIndex` + `state.SubtitleStream?.Index` |
| Codecs de salida | `state.ActualOutputVideoCodec`, `state.ActualOutputAudioCodec` |
| Parámetros de encoding | `request.VideoBitRate`, `state.OutputVideoBitrate`, `state.OutputWidth/Height`, `request.MaxWidth/MaxHeight` |

Cuando el flag está **desactivado**, se conserva el comportamiento previo: la clave se saltea con
`deviceId` + `playSessionId`, así cada cliente obtiene su propio job.

`GetOutputFilePath` (privado) llama a `ComputeShareKey` pasando
`encodingOptions.EnableSharedTranscodeJob`, `streamingRequest.DeviceId` y
`streamingRequest.PlaySessionId` (ver `StreamingHelpers.cs`, donde `state.OutputFilePath` se asigna
con esta función).

### 2.2 Reutilización del job y registro de consumidores: `TranscodeManager`

`MediaBrowser.MediaEncoding/Transcoding/TranscodeManager.cs` (interfaz
`MediaBrowser.Controller/MediaEncoding/ITranscodeManager.cs`):

- **Reutilización**: como todos los clientes con la misma configuración de streams caen en la misma
  `OutputFilePath`, el flujo HLS (`DynamicHlsController`) protege el arranque de FFmpeg con un lock
  por ruta (`ITranscodeManager.LockAsync(outputPath, …)`, respaldado por un `AsyncKeyedLocker` en
  `TranscodeManager`) y un doble chequeo de existencia del playlist. Si el playlist ya existe, el
  cliente adjunta el job existente en lugar de iniciar uno nuevo.
- **Contador de referencias**: `TranscodingJob.ActiveRequestCount`
  (`MediaBrowser.Controller/MediaEncoding/TranscodingJob.cs`, con `IncrementActiveRequestCount()` /
  `DecrementActiveRequestCount()`). El cliente que inicia el transcode se registra como primer
  consumidor (`ActiveRequestCount = 1`).
- **Registro de consumidores** en `TranscodeManager`:
  - `RegisterTranscodingConsumer(TranscodingJob job, string? deviceId, string? playSessionId)` —
    incrementa `ActiveRequestCount` y anota al cliente en el diccionario
    `_transcodingConsumers` (clave `ConsumerKey(DeviceId, PlaySessionId)`).
  - `UnregisterTranscodingConsumer(string? deviceId, string? playSessionId)` — desuscribe a un
    cliente concreto.
  - `GetTranscodingConsumers(TranscodingJob job)` — enumera los `(DeviceId, PlaySessionId)` de todos
    los consumidores de un job.
  - `HasConsumers(TranscodingJob job)` (privado) — usado al barrer jobs al detenerse un dispositivo.
- **`KillTranscodingJobs(deviceId, playSessionId, deleteFiles)`** desuscribe primero al cliente que
  se va (buscando por la clave de consumidor, nunca por el `PlaySessionId` del job, porque un job
  compartido conserva la identidad de quien lo inició) y decrementa el contador. El proceso FFmpeg
  **solo se termina cuando el último consumidor se va** (`DecrementActiveRequestCount() <= 0`).
  Además, `KillTranscodingJob` revalida bajo lock: si `ActiveRequestCount > 0` deja el transcode
  corriendo ("still has N consumer(s); leaving the transcode running").
- `OnTranscodeEndRequest(job)` decrementa el contador y desregistra los consumidores de ese
  play session; solo cuando llega a 0 se reinicia el kill timer de inactividad.

### 2.3 Resolución por `playSessionId`: `GetTranscodingJob`

`TranscodeManager.GetTranscodingJob(string playSessionId)` resuelve un job:

1. Primero por el `PlaySessionId` del **creador** del job (coincidencia directa).
2. Si no hay job activo directo, iterando `_transcodingConsumers`: por el `PlaySessionId` de
   **cualquier consumidor registrado**.

Así, las operaciones que solo conocen la sesión de un cliente (ping, kill por dispositivo, control
de reproducción) siguen funcionando sobre un job compartido.

## 3. A/V independiente por cliente (decisión D1 = C)

- El **audio y el subtítulo siguen siendo elección libre de cada cliente**: nadie fuerza la pista de
  otro dispositivo.
- En esta iteración un job se comparte **solo cuando la selección de video + audio + subtítulo
  coincide** (y los parámetros de encoding también). Por eso los índices de audio y subtítulo forman
  parte de la clave de `ComputeShareKey`.
- **Evolución futura (no implementada)**: compartir únicamente el video, con jobs de audio/subtítulo
  separados por cliente. La clave concentra los tres índices en un solo sitio (`ComputeShareKey`)
  precisamente para que esa separación sea un cambio acotado en el futuro.

## 4. Contrato de resync de subtítulos

### Componentes

- `Emby.Server.Implementations/SyncPlay/Group.cs`:
  - `MaxPlaybackOffset` (ms, default 500) y `MaxSubtitleResyncTicks`, derivado en ticks de
    `MaxPlaybackOffset`.
  - `ClampSubtitleResyncTicks(long driftTicks)` → `Math.Clamp(driftTicks, -MaxSubtitleResyncTicks, MaxSubtitleResyncTicks)`:
    acota cualquier drift al rango permitido.
  - `NewSyncPlayCommand(...)` publica `RelativeSubtitleOffsetTicks` solo si
    `Group.EnableSubtitleResync` está activo; el valor se pasa siempre por `ClampSubtitleResyncTicks`.
- `MediaBrowser.Model/SyncPlay/SendCommand.cs`:
  - `RelativeSubtitleOffsetTicks` (`long?`) es **relativo, nunca absoluto**: el cliente debe sumarlo
    al offset de subtítulo que el usuario eligió manualmente en ese dispositivo. `null` significa
    que el comando no lleva corrección de subtítulos.
  - El XML doc de la propiedad lo deja explícito: el servidor nunca debe publicar un offset absoluto
    aquí.
- `Group.EnableSubtitleResync` se fija desde `SyncPlayManager` a partir de
  `EncodingOptions.EnableSubtitleResync` (see `ApplicationHost.cs`, que lo inyecta al crear el
  `SyncPlayManager`).

### Limitación actual y honesta

**No existe medición de drift cliente-servidor.** El servidor no sabe en qué posición de subtítulo
está cada miembro, así que el valor publicado hoy es `ClampSubtitleResyncTicks(0)` — es decir, `0`
acotado (el contrato "relativo, acotado, nunca absoluto" queda vigente desde el día uno aunque el
valor transportado sea 0). Para que la corrección sea efectiva falta que el cliente **reporte su posición
real** de subtítulo al grupo; entonces `NewSyncPlayCommand` podrá publicar el drift medido (acotado).

## 5. Feature flags

Ambos flags viven en `MediaBrowser.Model/Configuration/EncodingOptions.cs` y son `false` por defecto.

| Flag | Default | Al activarlo | Al desactivarlo |
|---|---|---|---|
| `EncodingOptions.EnableSharedTranscodeJob` | `false` | `ComputeShareKey` excluye `deviceId`/`playSessionId`; clientes idénticos comparten un FFmpeg. | La clave vuelve a incluir los ids de cliente: cada cliente genera su propio job (comportamiento previo). |
| `EncodingOptions.EnableSubtitleResync` | `false` | `NewSyncPlayCommand` publica `RelativeSubtitleOffsetTicks` (hoy `0` acotado). | El comando no lleva `RelativeSubtitleOffsetTicks` (`null`). |

**Rollback**: poner ambos flags a `false` en la configuración de encoding y reiniciar el servidor.
No hay estado persistente ni formato de datos nuevo que limpiar; sin los flags, el servidor se
comporta exactamente como antes.

## 6. Limitaciones conocidas

1. **Seek divergente entre clientes.** SyncPlay sincroniza comandos, no positions de segmento por
   cliente; dos miembros que pausaron/seekearon en momentos distintos pueden pedir rangos de tiempo
   distintos y, al compartir el job de video, el HLS compartido refleja el estado de quien lo
   arrancó. No hay reconciliación de seek por job compartido en esta iteración.
2. **Perfiles heterogéneos.** Si un cliente hace direct-play y otro transcode (o perfiles con distinto
   `UserAgent`), no comparten job: el hash incluye `UserAgent`, codecs y bitrate de salida. La
   compartición solo ocurre entre clientes con parámetros equivalentes.
3. **HLS vs progressive.** El mecanismo de reutilización (lock por ruta + playlist existente) es el
   propio de HLS; los streams progressive (`FileStreamResponseHelpers`) se benefician indirectamente
   de la misma `OutputFilePath` compartida, pero su ciclo de vida de proceso no pasa por el
   playlist `.m3u8`.
4. **DRM.** No se aborda. Si una fuente requiriera DRM/watermarking por cliente, la compartición de
   un único proceso FFmpeg sería incompatible y el flag debe permanecer desactivado para ese contenido.
5. **Sin medición de drift de subtítulos.** El valor publicado es `0` acotado (ver sección 4).

## 7. Verificación

Tests que cubren el comportamiento (los filtros usan nombres reales de las clases de test):

```bash
# Clave de reutilización + registro/teardown de consumidores (12 tests)
dotnet test tests/Jellyfin.Api.Tests --filter "FullyQualifiedName~SharedTranscodeJob"

# Contrato de resync relativo de subtítulos (5 tests)
dotnet test tests/Jellyfin.Server.Implementations.Tests --filter "FullyQualifiedName~SharedTranscodeSubtitleResync"

# Comportamiento previo con los flags apagados (6 tests)
dotnet test tests/Jellyfin.Api.Tests --filter "FullyQualifiedName~LegacyTranscodeBehaviour"

# Resync ausente con el flag apagado (1 test)
dotnet test tests/Jellyfin.Server.Implementations.Tests --filter "FullyQualifiedName~LegacySubtitleResync"

# Regresión de SyncPlay en general (42 tests)
dotnet test --filter "FullyQualifiedName~SyncPlay"
```

Clases de test implicadas:

| Archivo | Filtro |
|---|---|
| `tests/Jellyfin.Api.Tests/Helpers/SharedTranscodeJobTests.cs` | `SharedTranscodeJob` |
| `tests/Jellyfin.Api.Tests/Helpers/LegacyTranscodeBehaviourTests.cs` | `LegacyTranscodeBehaviour` |
| `tests/Jellyfin.Server.Implementations.Tests/SyncPlay/SharedTranscodeSubtitleResyncTests.cs` | `SharedTranscodeSubtitleResync` |
| `tests/Jellyfin.Server.Implementations.Tests/SyncPlay/LegacySubtitleResyncTests.cs` | `LegacySubtitleResync` |