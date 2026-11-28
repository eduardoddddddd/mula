# mula

Cliente eD2k/Kad de terminal, pensado sobre todo para SSH, con **su propio motor**: no necesita aMule ni aMule Modern. La interfaz es a pantalla completa al estilo Claude Code: pestañas, tablas, una caja de entrada abajo y órdenes con `/` que se autocompletan.

![Búsqueda en mula: dos pestañas, la de «ubuntu iso» en vivo con la ficha del resultado seleccionado](docs/capturas/buscar.png)

Hay dos piezas en el mismo `mula.exe`:

- **El motor** (`mula servicio`): habla Kad (búsquedas por palabra y de fuentes), descarga de varias fuentes a la vez con ofuscación y compresión, verifica cada parte con MD4 y reanuda tras cortes. También **comparte y sube**: la carpeta de completos y las partes ya verificadas de lo que está bajando, con cola de subida, créditos e intercambio de fuentes. Corre en segundo plano y **sobrevive al cierre de la sesión SSH**. Por dentro expone el mismo protocolo de control (EC) que amuled, en `127.0.0.1`.
- **La interfaz** (`mula`): se conecta a ese motor. Si está parado, ofrece arrancarlo.

Cómo está hecho el cliente y qué falta: [docs/cliente-ed2k.md](docs/cliente-ed2k.md).

## Capturas

| Descargas (motor propio) | Ayuda (`?`) |
|---|---|
| ![Vista Descargas con la ISO netinst de Debian bajando por Kad](docs/capturas/descargas.png) | ![Pantalla de ayuda con teclas y órdenes](docs/capturas/ayuda.png) |

## Uso

```powershell
ssh rogally          # y luego:
mula                 # interfaz (ofrece arrancar el motor si está parado)
mula --iniciar       # la abre y arranca el motor sin preguntar
mula estado          # Kad, velocidades y cola numerada
mula buscar debian netinst      # recuento en vivo; deja la lista numerada
mula bajar 1 3                  # descarga los resultados 1 y 3
mula add "ed2k://|file|…|/"
mula pausa 2 | reanudar 2 | cancelar 2 | limpiar   # por número de «mula estado», hash o «todas»
mula compartidos
mula iniciar | parar
```

Para scripts y bots, `estado`, `buscar` y `compartidos` aceptan `--json` (solo JSON en stdout).

En una sola línea: `ssh -t rogally mula` (hace falta `-t` para tener terminal).

`mula iniciar` lanza el motor por WMI para que **sobreviva al cerrar la sesión SSH**. `mula parar` lo cierra; la cola, el progreso de cada archivo y los nodos de Kad quedan guardados y se retoman al volver a arrancar.

### Teclas

| Tecla | Acción |
|---|---|
| Tab / ← → (caja vacía) | cambiar de vista: Descargas, Buscar, Compartidos, Red, Registro |
| ↑ ↓ RePág AvPág | mover la selección |
| Espacio | marcar varias filas (Esc desmarca) |
| Enter (caja vacía) | pausa/reanuda o descarga el resultado, según la vista |
| Supr | cancelar descarga (pide confirmación) |
| Ctrl+← → / Alt+1…9 | pestañas de búsqueda; Ctrl+W cierra la actual |
| Alt+I | inspector de la descarga (1 mapa y archivo, 2 fuentes); en Compartidos, la red |
| Alt+V | modo secuencial y vista previa de la descarga |
| Alt+Y | copia el enlace ed2k de la fila al portapapeles de tu equipo (OSC 52, también por SSH) |
| Alt+S | cambia el orden en Buscar y Compartidos (fuentes, tamaño, nombre) |
| ? | ayuda · Ctrl+C sale (el motor sigue) |

Texto sin barra: un `ed2k://` se añade a la cola; cualquier otra cosa busca en Kad. Escribe `/` para ver todas las órdenes: `/rebuscar`, `/pausa`, `/reanudar`, `/cancelar`, `/limpiar`, `/filtrar`, `/ordenar`, `/copiar`, `/vista`, `/inspector`, `/vigilar`, `/limites`, `/motor`…

Las teclas nuevas usan Alt para no robarle letras a la caja de entrada: una «v» suelta tiene que poder escribirse.

### Búsquedas en pestañas

Cada búsqueda nueva abre una pestaña y congela las anteriores con sus resultados; desde una pestaña congelada se puede descargar igual (mula usa el enlace ed2k con hash y tamaño). `/rebuscar` relanza la pestaña actual. Las pestañas se guardan en `%USERPROFILE%\.mula\searches.json`.

### Buscar sin tragarse falsos

- Cada resultado trae tamaño, fuentes y, si Kad las da, duración · bitrate · códec y su PublishInfo: nombres distintos, publicadores y confianza. Kad no da el número de fuentes completas ni la fecha de publicación; lo más parecido a «se comparte ahora» son las fuentes (los nodos tiran las que no se republican en 5 h).
- **Escudo anti-fakes**: ⚠ en ejecutables camuflados (`.mkv.exe`, `.scr`…), vídeos grandes que dicen durar segundos, miles de fuentes según un solo nodo o el mismo hash con muchos nombres. Al bajar, la cabecera del archivo se compara con su extensión (MKV, MP4, AVI, MP3, FLAC, PDF, ZIP/EPUB, RAR, 7z) y se avisa si las fuentes lo llaman distinto.
- ✓ marca lo que ya está en la cola o en Compartidos.
- `/filtrar película !cam >700m <4g` filtra; `/filtrar` sin nada lo quita.
- `/vigilar "debian netinst" --max 1g --ext iso` repite la búsqueda cada `WatchHours` horas y añade solo (como mucho 3 por vuelta) lo nuevo que encaje y no parezca falso. `/vigilar` las lista; `/vigilar borrar 1` quita una.

### Vista previa

`/vista` (Alt+V) pone una descarga en modo secuencial: primero el bloque inicial y el final (cabecera e índice), luego las partes en orden. La ficha muestra una dirección `http://127.0.0.1:60790/preview/<hash>` que sirve lo ya descargado con `Range`: se puede abrir en VLC o mpv al 2-3 %. Por SSH, con un túnel: `ssh -L 60790:127.0.0.1:60790 rogally`. `PreviewBind` y `PreviewPort` en `mula.conf` (0 la desactiva).

## Compartir y subir

mula comparte todo lo que hay en la carpeta de completos (`IncomingDir`), las carpetas de `SharedDirs` y las partes ya verificadas de las descargas en curso. Los hashes se calculan una vez y se guardan; la primera vez se reaprovechan los del `known.met` de aMule si lo hay, así que no relee cientos de GB.

- **Cola de subida** con `UploadSlots` huecos (6 por defecto). Se ordena por espera × créditos: quien nos ha dado datos sube puestos, como en eMule. Cada hueco dura una parte (~9,3 MB) o una hora si hay más gente esperando. Luego vuelve a la cola.
- **Compresión** con zlib para quien la acepta, salvo lo que ya va comprimido (vídeo, audio, archivadores, imágenes).
- **Intercambio de fuentes**: quien nos baja algo que también estamos bajando recibe las fuentes que conocemos, y nosotros se las pedimos a las nuestras.
- **HighID o LowID.** Cada hora el motor pide a unos nodos Kad que prueben su puerto TCP (`TcpPort` en `mula.conf`). Si alguno conecta, somos HighID: se publican en Kad las fuentes y las palabras de lo compartido, y los demás pueden pedirnos archivos. Si no, somos LowID: se descarga igual, pero nadie de fuera puede conectarnos. Para ser HighID hay que abrir ese puerto TCP en el router hacia el equipo, y en el cortafuegos de Windows para `mula.exe`. La cabecera de la interfaz y `mula estado` dicen cuál es el caso.
- **Límites** en KiB/s con `/limites` (se guardan en `MaxDownload` y `MaxUpload`).
- La pestaña **Red** muestra los huecos de subida (velocidad, progreso del hueco, ahorro zlib y créditos), la cola por puntuación y el estado de Kad y de los puertos.

## Al terminar una descarga

- Va a `VideoDir`, `AudioDir`, `BookDir` o `RomDir` según su tipo (vacías = `IncomingDir`), y esas carpetas también se comparten. Si el destino está en otra unidad, se copia y se renombra al final; sin espacio, la descarga queda en «Sin espacio» y se reanuda cuando lo haya.
- Un `.zip` de solo audio (con portadas, `.cue`…) se extrae en `AudioDir/<nombre>/` sin sobrescribir nada y protegido contra rutas que se salen; el `.zip` se queda y se sigue compartiendo.
- `OnCompleteUrl` recibe un POST JSON (nombre, ruta, tamaño, hash, tipo, enlace y lo extraído) y `OnCompleteCmd` (con `OnCompleteArgs`) se lanza con `MULA_FILE`, `MULA_NAME`, `MULA_HASH`, `MULA_SIZE` y `MULA_KIND` en el entorno: los datos nunca se pegan en la orden.

## Dónde guarda las cosas

Todo en `%USERPROFILE%\.mula\motor`:

- `mula.conf`: puerto y contraseña EC (aleatoria), carpeta de completos (`IncomingDir`) y de temporales (`TempDir`), puerto TCP de subida (`TcpPort`, elegido al azar la primera vez), límites, huecos y carpetas compartidas extra (`SharedDirs`, separadas por `;`). La primera vez, si hay un perfil de aMule Modern, hereda su carpeta de completos.
- `descargas.json` (la cola), `temp\*.part` y `*.part.json` (los parciales, con hasta 30 fuentes buenas para retomarlas sin Kad), `compartidos.json` (hashes de lo compartido), `creditos.json`, `vigiladas.json`, `nodes.dat` y `kadid` (Kad), `userhash` (la identidad del cliente; no se debe cambiar) y `mula.log`.
- En `%USERPROFILE%\.mula`: `searches.json` (pestañas de búsqueda) y `ultima-busqueda.json` (para `mula bajar`).

Para el primer arranque Kad usa el `nodes.dat` de aMule si lo encuentra; si no, uno que va dentro de mula.

## Lo que aún no hace

Abrir puertos solo (UPnP/NAT-PMP), servidores eD2k (solo Kad), «buddy» o callback UDP para que un LowID pueda recibir peticiones, reask por UDP, AICH, SecureIdent y ofuscación UDP de lo que enviamos. Detalle en [docs/cliente-ed2k.md](docs/cliente-ed2k.md).

## Instalar

```powershell
.\scripts\Install.ps1
```

Publica en `%USERPROFILE%\.mula\bin` y lo añade al PATH de usuario. Necesita el runtime de .NET 10. Si el motor está en marcha, antes: `mula parar`. No se instala en AppData a propósito: una instalación hecha desde dentro de una app MSIX (por ejemplo, una sesión de Claude de escritorio) acaba en la copia privada de AppData de esa app, invisible para SSH.

Opciones: `--perfil <carpeta>` (o `MULA_PROFILE`). Con `--amule` (o `MULA_MOTOR=amule`) mula vuelve a manejar el `amuled` de aMule Modern en vez del motor propio; queda como salida de emergencia.

## Código

- `src/Ed2k`: el cliente eD2k/Kad propio, sin dependencias: MD4, Kademlia, búsquedas, ofuscación, descargas con varias fuentes, compartidos (`Share`) y subida (`Upload`).
- `src/Mula`: terminal ANSI propia, vistas y órdenes; `OwnEngine.cs` es el motor (`mula servicio`) con su servidor EC.
- `src/Amule`: cliente EC (el mismo protocolo sirve para el motor propio y para amuled).
- `tests/Ed2k.Tests`: pruebas sin red (197) (`dotnet run --project tests/Ed2k.Tests`); `mula kad …` son órdenes de laboratorio contra la red real.
- Compilación Debug: `MULA_KEYS="ubuntu iso{enter}{wait5}"` reproduce teclas para probar la interfaz.

Licencia GPL-2.0-or-later.
