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
mula estado          # Kad, velocidades y cola, en texto
mula buscar debian netinst
mula add "ed2k://|file|…|/"
mula iniciar | parar
```

En una sola línea: `ssh -t rogally mula` (hace falta `-t` para tener terminal).

`mula iniciar` lanza el motor por WMI para que **sobreviva al cerrar la sesión SSH**. `mula parar` lo cierra; la cola, el progreso de cada archivo y los nodos de Kad quedan guardados y se retoman al volver a arrancar.

### Teclas

| Tecla | Acción |
|---|---|
| Tab / ← → (caja vacía) | cambiar de vista: Descargas, Buscar, Compartidos, Registro |
| ↑ ↓ RePág AvPág | mover la selección |
| Espacio | marcar varias filas (Esc desmarca) |
| Enter (caja vacía) | pausa/reanuda o descarga el resultado, según la vista |
| Supr | cancelar descarga (pide confirmación) |
| Ctrl+← → / Alt+1…9 | pestañas de búsqueda; Ctrl+W cierra la actual |
| ? | ayuda · Ctrl+C sale (el motor sigue) |

Texto sin barra: un `ed2k://` se añade a la cola; cualquier otra cosa busca en Kad. Escribe `/` para ver todas las órdenes: `/rebuscar`, `/pausa`, `/reanudar`, `/cancelar`, `/limpiar`, `/carpetas`, `/motor`…

### Búsquedas en pestañas

Cada búsqueda nueva abre una pestaña y congela las anteriores con sus resultados; desde una pestaña congelada se puede descargar igual (mula usa el enlace ed2k con hash y tamaño). `/rebuscar` relanza la pestaña actual. Las pestañas se guardan en `%USERPROFILE%\.mula\searches.json`.

## Compartir y subir

mula comparte todo lo que hay en la carpeta de completos (`IncomingDir`), las carpetas de `SharedDirs` y las partes ya verificadas de las descargas en curso. Los hashes se calculan una vez y se guardan; la primera vez se reaprovechan los del `known.met` de aMule si lo hay, así que no relee cientos de GB.

- **Cola de subida** con `UploadSlots` huecos (6 por defecto). Se ordena por espera × créditos: quien nos ha dado datos sube puestos, como en eMule. Cada hueco dura una parte (~9,3 MB) o una hora si hay más gente esperando. Luego vuelve a la cola.
- **Compresión** con zlib para quien la acepta, salvo lo que ya va comprimido (vídeo, audio, archivadores, imágenes).
- **Intercambio de fuentes**: quien nos baja algo que también estamos bajando recibe las fuentes que conocemos, y nosotros se las pedimos a las nuestras.
- **HighID o LowID.** Cada hora el motor pide a unos nodos Kad que prueben su puerto TCP (`TcpPort` en `mula.conf`). Si alguno conecta, somos HighID: se publican en Kad las fuentes y las palabras de lo compartido, y los demás pueden pedirnos archivos. Si no, somos LowID: se descarga igual, pero nadie de fuera puede conectarnos. Para ser HighID hay que abrir ese puerto TCP en el router hacia el equipo, y en el cortafuegos de Windows para `mula.exe`. La cabecera de la interfaz y `mula estado` dicen cuál es el caso.
- **Límites** en KiB/s con `/limites` (se guardan en `MaxDownload` y `MaxUpload`).

## Dónde guarda las cosas

Todo en `%USERPROFILE%\.mula\motor`:

- `mula.conf`: puerto y contraseña EC (aleatoria), carpeta de completos (`IncomingDir`) y de temporales (`TempDir`), puerto TCP de subida (`TcpPort`, elegido al azar la primera vez), límites, huecos y carpetas compartidas extra (`SharedDirs`, separadas por `;`). La primera vez, si hay un perfil de aMule Modern, hereda su carpeta de completos.
- `descargas.json` (la cola), `temp\*.part` y `*.part.json` (los parciales), `compartidos.json` (hashes de lo compartido), `creditos.json`, `nodes.dat` y `kadid` (Kad), `userhash` (la identidad del cliente; no se debe cambiar) y `mula.log`.

Para el primer arranque Kad usa el `nodes.dat` de aMule si lo encuentra; si no, uno que va dentro de mula.

## Lo que aún no hace

Servidores eD2k (solo Kad), «buddy» o callback UDP para que un LowID pueda recibir peticiones, reask por UDP, AICH, SecureIdent y ofuscación UDP de lo que enviamos. Detalle en [docs/cliente-ed2k.md](docs/cliente-ed2k.md).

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
- `tests/Ed2k.Tests`: pruebas sin red (138) (`dotnet run --project tests/Ed2k.Tests`); `mula kad …` son órdenes de laboratorio contra la red real.
- Compilación Debug: `MULA_KEYS="ubuntu iso{enter}{wait5}"` reproduce teclas para probar la interfaz.

Licencia GPL-2.0-or-later.
