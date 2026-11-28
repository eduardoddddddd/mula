# Cliente eD2k/Kad propio (sin amuled)

Objetivo: que mula hable directamente con la red eD2k/Kad, sin depender del binario `amuled`. Se conserva la red y el contenido actuales y se elimina la dependencia del motor C++.

Referencia: código de aMule 3.0.1 (`github.com/amule-org/amule`, etiqueta `3.0.1`, GPL-2.0-or-later, igual que mula). En rogg14 está clonado en `C:\Users\Edu\source\amule-ref`. La especificación pública está incompleta: cuando haya duda, lo que vale es lo que hace aMule.

## Dónde vive

- `src/Ed2k`: librería sin dependencias externas (`Mula.Ed2k`). Hash, enlaces, Kad y, más adelante, el protocolo de cliente TCP.
- `tests/Ed2k.Tests`: pruebas como ejecutable de consola (mismo estilo que aMule Modern, sin paquetes NuGet).
- `mula kad …`: órdenes de laboratorio para probar contra la red real mientras el motor propio madura. La interfaz sigue usando amuled hasta la fase 5.

## Fases

| Fase | Qué | Prueba de que funciona |
|---|---|---|
| 1 | MD4, hash ed2k (partes de 9 728 000 bytes), enlaces `ed2k://`, `nodes.dat`, bootstrap Kad2 por UDP sin cifrar | Vectores RFC 1320, hashes que coinciden con los de aMule y respuesta `KADEMLIA2_BOOTSTRAP_RES` de nodos reales |
| 2 | Tabla de enrutamiento Kademlia (k-buckets), `HELLO`, `KADEMLIA2_REQ/RES` (búsqueda iterativa de nodos), `PING/PONG`, guardar `nodes.dat` | Encontrar los nodos más cercanos a un ID cualquiera |
| 3 | Búsqueda por palabra (`SEARCH_KEY_REQ`, etiquetas de resultado) y de fuentes (`SEARCH_SOURCE_REQ`) | Misma búsqueda en mula-propio y en amuled con resultados parecidos |
| 4 | Cliente TCP eD2k: saludo `OP_HELLO`, ofuscación RC4, petición de archivo, hashset, `REQUESTPARTS`, recepción de bloques (con zlib), verificación MD4 por parte y AICH | Descargar un archivo pequeño y que el hash ed2k coincida |
| 5 | Gestor de descargas: varias fuentes, reanudación (`.part` y `.part.met` propios), cola, límites | Sustituir a amuled en la vista Descargas |
| 6 | Ser buen vecino: subir, cola de subida, créditos, publicar fuentes en Kad, LowID/buddy, ofuscación Kad UDP, servidores eD2k | Ratio de subida razonable y velocidades parecidas a aMule |

### Estado

- **Fase 1, hecha (27-11-2026).** 39 de 40 nodos reales contestan al bootstrap en claro. El hash ed2k coincide con el de aMule en compartidos de unos 700 MB.
- **Fase 2, hecha (27-11-2026).**
  - Lo que incluye: `RoutingTable` (128 cubos, K = 10), `KadNode` (BOOTSTRAP, HELLO, PING/PONG, KADEMLIA2_REQ/RES, respuestas a peticiones ajenas), búsqueda iterativa con α = 3, etiquetas Kad, escritura de `nodes.dat` y **descifrado** de paquetes Kad ofuscados.
  - Prueba en la red real (`mula kad cercanos --doble`): dos nodos con semillas distintas encuentran los mismos 10 nodos más cercanos (10/10) en ~1 s, y 6 de 6 HELLO_RES llegan descifrados.
  - Prueba local: red simulada de 40 nodos en 127.0.0.1.
- **Fase 3, hecha (27-11-2026).**
  - Lo que incluye: `KadKeyword` (palabras, clave = la más larga, MD4 big-endian), SEARCH_KEY_REQ con el resto de palabras como filtro, SEARCH_SOURCE_REQ y SEARCH_RES con etiquetas, más `KadFileResult` y `KadSourceResult`.
  - Prueba en la red real:
    - `mula kad buscar debian iso`: 11 de 12 nodos responsables contestan y salen 421 archivos distintos en ~13 s.
    - `mula kad fuentes <ed2k de debian-13.7.0-amd64-netinst.iso>`: 3 fuentes directas con IP:puerto, cuyas opciones de cifrado son 0x02, 0x03 y 0x07. La de 0x07 exige ofuscación, así que la fase 4 necesita el cifrado TCP.
  - Prueba local: búsqueda por palabra y de fuentes en la red simulada.
- **Fase 4, hecha para descargar de una sola fuente (27-11-2026).**
  - Lo que incluye, en `src/Ed2k/Tcp`:
    - `Ed2kConnection`: cabecera TCP, paquetes comprimidos 0xD4 y ofuscación RC4 cliente → cliente.
    - `Ed2kTag`: formato clásico y compacto, STR1..16.
    - `Ed2kHello`, con un hash de usuario persistente en `~/.mula/userhash`.
    - `Ed2kDownloader`: HELLO → REQUESTFILENAME + SETREQFILEID → FILESTATUS → HASHSET (comprobado contra el hash del archivo) → STARTUPLOADREQ → cola o ACCEPT → REQUESTPARTS (3 bloques de 180 KiB) → SENDINGPART, con MD4 por parte y hash ed2k final.
  - Prueba contra el aMule 3.0.1 de la Ally (`mula kad descargar … --fuente 192.168.1.13:60761`):
    - En claro: 2/2 partes con MD4 correcto.
    - Ofuscado: archivo completo de 714,6 MB en 87 s (7,5 MB/s), 78/78 partes y **hash ed2k del archivo correcto**.
  - Prueba en Internet: con las fuentes de Kad, un aMule 2.3.3 desconocido nos dio hueco y la parte 1 de `debian-13.7.0-amd64-netinst.iso` llegó con el MD4 correcto (38 KB/s, el límite de esa persona). La fuente que exige ofuscación no acepta ni la conexión TCP: está apagada o detrás de un cortafuegos.
  - Pruebas locales: un subidor falso (`tests/Ed2k.Tests/FakeUploader.cs`) con la parte servidora de la ofuscación, cola y bloques de 10 KiB. Descarga completa en claro y ofuscada; 92 comprobaciones.
- **Fase 5, motor hecho (27-11-2026); falta conectarlo a la interfaz.**
  - Lo que incluye:
    - `PartFile`: datos en `.part` y estado en `.part.json` (hashset, partes verificadas, bloques sueltos y bytes corruptos). Reanudable.
    - `Ed2kSourceSession`: siempre tres bloques en vuelo, compresión zlib (`OP_COMPRESSEDPART`, ya anunciada en el saludo) y, ante una parte corrupta, cuelga y reconecta.
    - `Ed2kDownload`: hasta 8 fuentes a la vez, búsqueda de fuentes en Kad cada 15 min (o al quedarse sin fuentes), reask TCP cada 10 min para no perder el puesto en colas ajenas, descarte de fuentes que fallan y **modo final** (en el último tramo, una fuente ociosa duplica bloques de otra más lenta).
    - Orden `mula kad bajar <ed2k> [--fuente ip:puerto@hash]…`.
  - Prueba real: 697,7 MB desde tres fuentes (la Ally por LAN con 602 MB, un aMule 3.2.0 de Internet con 95 MB y un aMule 2.3.3 con 1 MB), con picos de **24 MB/s**. Las 76 partes estaban verificadas a los 45 s y el hash final es correcto.
  - Reanudación real: se cortó al 20 %, se relanzó con la misma orden y bajó solo lo que faltaba.
  - Pruebas locales (101): varias fuentes con disponibilidad parcial y compresión, parte corrupta repetida, reanudación y modo final con una fuente muy lenta.
  - Pendiente:
    - Conectarlo a la vista Descargas de mula, en lugar de amuled.
    - Límites de velocidad (hecho en la fase 6).
    - Elegir primero las partes más raras (hecho en la fase 6).
    - Intercambio de fuentes (hecho en la fase 6).
    - Reask por UDP.
- **Producto único (27-11-2026).** mula ya no necesita aMule:
  - `mula servicio` (`src/Mula/OwnEngine.cs`) es el motor:
    - Kad con ID fijo y `nodes.dat` propio. Semilla incorporada para el primer arranque.
    - Cola persistente en `descargas.json`.
    - Un servidor EC en 127.0.0.1:60780 con la parte del protocolo que usa la interfaz: autenticación, estado, cola, añadir, pausar, reanudar, cancelar, limpiar, búsqueda Kad, registro y preferencias.
  - `mula` arranca y usa ese motor por defecto (perfil `~/.mula/motor`). `--amule` vuelve al amuled de aMule Modern como salida de emergencia.
  - En modo propio la interfaz oculta Servidores (y, hasta la fase 6, Compartidos), y busca siempre en Kad.
  - Probado en rogg14:
    - `iniciar` y `estado`: Kad conectado con 17 de 30 semillas.
    - `buscar debian netinst`: 43 resultados.
    - `add` de la netinst: baja de Internet a unos 300 KB/s.
    - `parar` e `iniciar`: la cola sigue desde el 2,1 %.
    - Interfaz real capturada en pseudoconsola: «ubuntu iso» da 332 resultados en vivo y la descarga aparece en la vista Descargas.
- **Fase 6, hecha salvo lo que exige ser accesible desde fuera (28-11-2026).**
  - Lo que incluye:
    - `src/Ed2k/Share`: `SharedLibrary` comparte la carpeta de completos, las de `SharedDirs` y las partes verificadas de las descargas en curso (`PartFile` implementa `IShareable`). Los hashes se guardan en `compartidos.json`; la primera vez salen del `known.met` de aMule si cuadran nombre, tamaño y fecha.
    - `src/Ed2k/Upload/Ed2kUploadServer.cs`, la parte servidora:
      - Acepta conexiones en claro y ofuscadas (`Ed2kConnection.AcceptAsync`).
      - Contesta a HELLO, REQUESTFILENAME, SETREQFILEID, HASHSETREQUEST y STARTUPLOADREQ.
      - Sirve bloques en trozos de 10 KiB, comprimidos con zlib si el otro lo acepta y el archivo no va ya comprimido.
      - Lleva la cola: puntuación = espera × créditos (`CreditStore`, fórmula de eMule). El hueco dura una parte o una hora; después OUTOFPARTREQS y a la cola.
      - Cuando se libera un hueco y el siguiente no está conectado, le llama él (HELLO + ACCEPTUPLOADREQ).
      - Atiende la prueba de cortafuegos de Kad (OP_KAD_FWTCPCHECK_ACK) y la conexión entrante con la que una fuente nos da hueco: `Ed2kDownload.TryAcceptGrantAsync` baja por ella.
    - Límites de bajada y de subida (`RateLimiter`, cubo de fichas).
    - Kad:
      - Prueba de cortafuegos TCP (KADEMLIA_FIREWALLED2_REQ), y responder a la de otros.
      - Publicar fuentes (PUBLISH_SOURCE_REQ, tipo 1/4) y palabras (PUBLISH_KEY_REQ).
      - Guardar lo que otros publican si somos accesibles por UDP.
    - Rarest first: `PartFile.Reserve` empieza por la parte que menos fuentes tienen, según su último FILESTATUS.
    - Intercambio de fuentes SX1 v4 (OP_REQUESTSOURCES / OP_ANSWERSOURCES), en los dos sentidos.
    - En el motor:
      - `TcpPort` fijo en `mula.conf`.
      - Prueba de cortafuegos al arrancar y cada hora. Solo si es accesible publica fuentes (cada 5 h) y palabras (cada 24 h).
      - Vista Compartidos, cabecera Kad con HighID/LowID, y resumen en `mula estado`.
  - Prueba real con aMule: el aMule 3.0.1 de la Ally bajó de mula un archivo de 30 MB, ofuscado y en un solo hueco, y lo dio por bueno (lo movió a completos). Para eso hubo que desactivar un momento su filtro de IP de la LAN; luego se restauró.
  - Prueba real con Kad: 6 nodos de Internet contestan a la prueba de cortafuegos con nuestra IP pública. Sin el puerto abierto en el router no conecta ninguno: LowID, como se espera.
  - Prueba real del intercambio de fuentes: pedir fuentes no hace que los aMule de Internet nos corten. Con la netinst de Debian (3 fuentes en Kad) ninguna nos pasó fuentes nuevas.
  - Arreglos posteriores (28-11-2026): caché de compartidos al cortar un escaneo, 64 bits por offset, LowID con ID 1, archivos de una parte, nombres repetidos en temporales, concurrencia de la cola y del gestor, y búsquedas seguidas. 161 pruebas.
  - Pruebas locales (138 al cerrar la fase):
    - Subida mula → mula ofuscada.
    - Cola de un hueco con rotación y llamada de vuelta.
    - Límite de subida, partes a medias, caché y known.met.
    - Créditos, rarest first, intercambio de fuentes (formato v1, v3 y v4, y una descarga que descubre otra fuente) y compresión.
    - Publicación y prueba de cortafuegos en una red Kad simulada.
  - Pendiente:
    - Sin probar fuera: ser HighID de verdad (publicar y recibir peticiones de Internet). Hace falta abrir `TcpPort` en el router y en el cortafuegos de Windows.
    - LowID «buddy» o callback UDP (tipos de fuente 3, 5 y 6).
    - Prueba de cortafuegos UDP: mientras no la haya, decimos que el UDP tiene cortafuegos y nadie nos usa como nodo de índice.
    - Reask por UDP, AICH, SecureIdent y servidores eD2k.
    - Ofuscar los paquetes Kad que enviamos.
    - `REQUESTPARTS_I64` con archivos de más de 4 GB: escrito, pero sin probar.

Estimación (sesiones largas de agente): fases 1-3, 3-4; fase 4, 2-3; fases 5-6, 6-8 más pruebas en la red real.

## Después de la fase 6 (28-11-2026)

- **Bloque 1, pulido.**
  - Mover el terminado entre volúmenes (copia a `.tmp`, renombra y borra) y estado 5 «Sin espacio».
  - Fuentes del enlace al arrancar, y las nuevas de un enlace repetido se suman. Hasta 30 fuentes buenas se guardan en el `.part.json`.
  - Mensajes reales al añadir, y validación inmediata de la búsqueda.
  - En la interfaz del motor propio: sin órdenes de servidores, ficha con partes, fuentes, corruptos y error, y telemetría de subida.
  - En Buscar: «ya en biblioteca», Media* y PublishInfo. Kad no da fuentes completas: PublishInfo son nombres, publicadores y confianza.
- **Bloque 3, escudo y vista previa.**
  - `FakeCheck`: avisos en los resultados, cabecera del bloque 0 frente a la extensión, y nombres de `OP_REQFILENAMEANSWER`.
  - Modo secuencial: bloque inicial y final primero, luego las partes en orden.
  - `PreviewServer`: HTTP con `Range` en 127.0.0.1:60790.
- **Bloque 4, interfaz por SSH, vigiladas, post-procesado y CLI.**
  - `/filtrar`, `/ordenar`, OSC 52 (Alt+Y) y `/vigilar` (`vigiladas.json`).
  - Destinos por tipo, extracción segura de zips de audio, `OnCompleteUrl` y `OnCompleteCmd`.
  - `--json` y `mula bajar`, `pausa`, `reanudar`, `cancelar` y `limpiar`.
  - Kad corta una búsqueda en cuanto contestan los nodos consultados (o 5 de cada 6 y 4 s de silencio). El motor lo avisa con la etiqueta 0x2FF.
- **Inspector.**
  - Alt+I en Descargas: mapa de partes, salud del archivo y fuentes en vivo.
  - Pestaña Red: huecos, cola y Kad.
  - Telemetría en JSON por las operaciones EC propias 0xF4 y 0xF5.
- **Bloque 2 (UPnP/NAT-PMP), sin hacer a propósito.** El router de casa tiene UPnP apagado y no habla NAT-PMP, así que el código no serviría allí sin cambiar antes la seguridad del router. Ver la conversación del 28-11-2026.
- **Etiquetas y operaciones EC propias** (amuled no las tiene):
  - Estadísticas: 0x2F0 (resumen).
  - Descargas: 0x2F2-0x2F7 (partes, cola, corruptos, error, aviso), 0x2FD-0x2FE (vista previa, secuencial) y 0x2E7-0x2E9 (en vuelo, libre, subido).
  - Resultados: 0x2F8-0x2FB (media, aviso, en biblioteca, PublishInfo) y 0x2FF (búsqueda terminada).
  - Vigiladas: 0x2E0-0x2E6.
  - Operaciones: 0xF0 (secuencial), 0xF1-0xF3 (vigiladas), 0xF4 y 0xF5 (inspector).
- 197 pruebas locales.

## Decisiones

- Intercambio de fuentes: solo SX1 (OP_REQUESTSOURCES, 16 bytes), anunciado como versión 4 en misc1. No se anuncia SX2: aMule 3.0.1 manda OP_REQUESTSOURCES2 suelto a quien dice soportarlo, pero al recibirlo comprueba que la carga mida 16 bytes, y mide 19, así que corta la conexión (`ClientTCPSocket.cpp`). Entre dos aMule no se nota porque van dentro de OP_MULTIPACKET, y eso no lo implementamos.
- Tras OUTOFPARTREQS no se manda CANCELTRANSFER: el que sube nos ha devuelto a su cola, y despedirse nos haría perder el puesto.
- Saludo: con el puerto TCP accesible (prueba de cortafuegos superada) se anuncia el puerto con ID 0. aMule nos trata entonces como HighID con la IP del socket, y cuando nos toca nos llama para darnos hueco. Sin puerto accesible se manda puerto 0 e ID 1: aMule nos trata como LowID y nos guarda el sitio hasta que volvamos a preguntar (`m_bAddNextConnect` en `UploadQueue.cpp`). Con ID 0 nos tomaría por HighID, intentaría llamarnos, fallaría y nos sacaría de su cola. El puerto se consulta en cada sesión.
- Formato de 64 bits: como aMule (`DownloadClient.cpp`, `UploadDiskIOThread.cpp`), OP_REQUESTPARTS_I64, OP_SENDINGPART_I64 y OP_COMPRESSEDPART_I64 se usan solo cuando algún offset del bloque o trozo pasa de 32 bits, no por el tamaño del archivo. A quien no anuncia archivos grandes no se le piden partes más allá de 4 GiB.
- Archivos de una parte de datos (hasta PARTSIZE exacto): no se manda OP_SETREQFILEID; si contesta con el nombre, lo tiene entero (`DownloadClient.cpp`).
- Temporales: `nombre.part`, o `nombre.HASH8.part` si ese nombre ya lo usa otro enlace con distinto hash.
- No se ofrece una descarga a medias sin ninguna parte verificada: se contesta «no tengo el archivo».
- Cola de subida: las transiciones de estado y los contadores de cola van bajo un cerrojo, y salir de la cola es idempotente. A los clientes que no son de la familia eMule se les manda el puesto con OP_QUEUERANK (uint32).
- No se publican fuentes en Kad sin una prueba de cortafuegos superada en la última hora y cuarto: con LowID y sin «buddy», aMule tampoco publica (nadie podría conectarnos).
- aMule descarta siempre las fuentes en 127.0.0.0/8 (`IsGoodIP`). Para probar en una sola máquina hay que usar su IP de la LAN y desactivar `FilterLanIPs`.

- Los nodos Kad v6 o superiores contestan al HELLO **cifrado con nuestro ID Kad**, aunque se lo pidamos en claro (`SendMyDetails` con `cryptTargetID`). Por eso el descifrado (`KadCrypt`) se adelantó a la fase 2:
  - Clave = MD5(ID Kad, 16 bytes, mismo orden que `WriteUInt128`, + 2 bytes aleatorios).
  - RC4 sin descartar los primeros bytes.
  - Magia `0x395F2EC1`, relleno y dos claves de verificación de 4 bytes (el comentario de aMule dice 2, pero el código lee 4).
- Mientras no exista la prueba de cortafuegos, nuestro HELLO lleva `KADMISCOPTIONS` = UDP y TCP con cortafuegos. Así los demás no nos meten en sus tablas, igual que hace aMule cuando no es accesible.
- Paquetes Kad enviados sin cifrar en las fases 1-3.
- Saludo TCP:
  - Se anuncia compatibilidad con aMule 3.0.1 (`SO_AMULE`) y el nombre real en `ET_MOD_VERSION` = «mula».
  - Solo se anuncian las capacidades implementadas: archivos grandes y ofuscación como cliente; ni compresión, ni intercambio de fuentes, ni AICH, ni UDP.
  - Se manda ID 0, así que el otro usa la IP desde la que conectamos. Mandar una IP que no cuadra activa el «paranoid filter» de aMule.
- El hash de usuario se crea una vez y no cambia: aMule banea a quien cambia de hash desde la misma IP.
- Ofuscación TCP: clave = MD5(hash de usuario del otro + 34/203 + 4 bytes aleatorios), descartando los 1024 primeros bytes de RC4. Los 5 primeros bytes (marcador y parte aleatoria) van en claro. Magia `0x835E6FC4`. El hash de usuario de una fuente sale de la respuesta Kad (`answer`).
- Búsqueda: se pregunta a los nodos encontrados por la búsqueda iterativa que comparten 8 bits o más con el objetivo (`SEARCHTOLERANCE` = 2^24 sobre la palabra alta). Se recogen respuestas durante una ventana fija, 8 s por defecto. El filtro por las demás palabras se aplica también en local, como subcadena, igual que el nodo remoto.
- Los ID que salen de un hash MD4 (palabras, archivos, usuarios) se leen como big-endian (`SetValueBE`). En el cable van como cuatro `uint32` little-endian, así que cada grupo de 4 bytes del hash aparece invertido. aMule acepta paquetes en claro (`EncryptedDatagramSocket::DecryptReceivedClient` los deja pasar si empiezan por `0xE4`/`0xE5`). La ofuscación llega en la fase 6.
- Cada ID Kad (128 bits) se serializa como cuatro `uint32` little-endian, de la palabra más significativa a la menos (`CFileDataIO::WriteUInt128`).
- Las IP en Kad son `uint32` en orden de host: `a.b.c.d` = `a<<24 | b<<16 | c<<8 | d`, escrito little-endian (`KadIPToString`).
- Hash ed2k: número de partes = `tamaño / PARTSIZE + 1`. La última puede quedar vacía (MD4 de nada) cuando el tamaño es múltiplo exacto. Con una sola parte, el hash del archivo es el de esa parte; si hay más, es el MD4 de los hashes concatenados (`ThreadTasks.cpp`, `KnownFile.cpp`).
