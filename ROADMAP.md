# Hoja de ruta (aprendido del codigo abierto de pyRevit 7.1)

pyRevit 7.1 ya trae su propio servidor MCP (`pyrevit mcp`, "agent runtime"). Se reviso su
documentacion para copiar las decisiones buenas. Nuestra arquitectura coincide en lo esencial
(proceso MCP separado de revit.exe + ExternalEvent en el hilo principal + dialogos descartados).

## Aplicado y verificado en Revit 2025 real
- **Dialogos descartados e informados** (`dialogs_dismissed`): probado con el dialogo
  "renombrar vistas del nivel".
- **`revit_busy` rapido**: con un dialogo modal abierto responde 503 en ~1.6 s (antes: 25 s de espera)
  y descarta la peticion para que no se ejecute despues. Probado con el dialogo "Proyecto nuevo".
- **`change_set`** (ids anadidos / modificados / eliminados) en cada escritura. Probado: cambiar una
  elevacion modifico 8 elementos dependientes; borrar un nivel modifico 11 y elimino 1.
- **Guardas**: `DocumentSaving`, `DocumentSavingAs` y `DocumentClosing` se cancelan mientras corre una
  tool (`guards_triggered`). Compilado y suscrito; no se pudo provocar un guardado para verlo actuar.
- **Varias instancias de Revit**: el add-in usa el primer puerto libre de 48884-48893 y escribe
  `~/.revit-mcp/instances/<pid>.json` (se borra al cerrar). El servidor MCP descubre la instancia viva
  mas reciente (sin `REVIT_MCP_URL`), ignora archivos obsoletos/basura. Probado en vivo (una instancia)
  y con pruebas automaticas (varias instancias, caidas, basura, puertos invalidos).
- Los avisos del add-in llegan a Claude en un 2o bloque de texto, tambien en errores.
- Resultados truncados a 32 KB (mismo limite inline que pyRevit).

- **Named pipe en vez de HTTP/TCP** (probado en vivo): sin puerto ni token; ACL solo para el usuario
  actual + denegacion de conexiones de red; nombre `revit-mcp-<pid>-<nonce 128 bits>` publicado en
  `instances/<pid>.json`; el cliente Python solo abre nombres con esa forma exacta y tiene timeout real.
  `revit_busy` sigue respondiendo en ~1.5 s. Revit cerro solo en ~6 s tras usarlo con escrituras.

- **`get_context` + parametro `document`** (probado con 2 proyectos abiertos): lista documentos y permite
  actuar sobre uno no activo; seleccion solo en el activo.
- **Tools de creacion** (probadas en vivo): `create_level`, `create_wall` (+ `list_wall_types`),
  `create_sheet`; metros, duplicados y muros degenerados rechazados con mensaje claro.

- **Ciclo de vida de proyectos** (probado en vivo, sin interfaz): `create_project`, `open_project`,
  `close_project` (guardar / descartar, activo o no). Permite al agente preparar y limpiar sus pruebas solo.
- Aviso de seguridad de Revit: tras recompilar la DLL Revit vuelve a preguntar aunque ya se haya elegido
  "Cargar siempre" (cambia la fecha/huella de la DLL). Firmar la DLL lo evitaria.

- **Pisos y habitaciones** (probado en vivo): `list_floor_types`, `create_floor`, `create_room`. Verificado:
  5 x 4 m con muros de 200 mm -> habitacion de 18.24 m2 (interior 4.8 x 3.8); modo automatico con 3 recintos;
  duplicados, puntos no cerrados, pajaritas y contornos alineados rechazados con mensaje claro.
  Lecciones de la API: leer areas solo tras `doc.Regenerate()`; `NewRooms2` deja habitaciones sin area que hay
  que borrar; `NewRooms2` necesita la fase de la vista activa.

- **Pruebas de integracion reales** (`tests/integration_live.py`, 17 pruebas contra Revit 2025 + `tests/resilience_live.py`).
  Encontraron y corrigieron: (1) un error no ignorable de Revit (muro de 1 mm) abria un dialogo que congelaba el
  puente -> `SetForcedModalHandling(false)` + manejador global `FailuresProcessing` que revierte y devuelve el
  motivo; (2) con varios clientes a la vez el pipe respondia "ocupado" y se creia que Revit no estaba -> reintentos
  en el cliente y 16 instancias en el add-in; (3) textos de 100 000 caracteres aceptados -> `maxLength`;
  (4) `create_room` en un nivel sin vista de planta daba una excepcion cruda -> mensaje claro.

## Ideas tomadas de otros proyectos abiertos (leidos 2026-12-18)
Fuentes: mcp-servers-for-revit (26 tools), Bimwright rvt-mcp (32 tools / 11 toolsets), oakplank/RevitMCP,
IbrahimFahdah/revit-claude-mcp (46 tools). El blog del servidor oficial de Autodesk (Revit 2027) dio 403: no leido.
- ~~**`batch_execute`**~~ HECHO (2026-12-18, probado en vivo: exito con referencias `$N.campo`, reversion total ante fallo, borrado). Origen (Bimwright): N operaciones en un `TransactionGroup` = un solo Ctrl+Z, y si una falla se revierte todo.
- ~~**Modo solo lectura**~~ HECHO 2026-12-18 (`REVIT_MCP_READ_ONLY=1`), junto con `backup_project` (obligatorio antes de escribir en proyectos existentes) y `undo_last_action`. Original:
- **Modo solo lectura / toolsets** (Bimwright `--read-only`, oakplank 3 modos): variable `REVIT_MCP_READ_ONLY=1` y
  `REVIT_MCP_TOOLSETS=query,create` que oculten tools de escritura/borrado.
- **Vista previa + confirmar** (oakplank): `preview_token` de un solo uso (10 min) ligado a documento/seleccion; la
  edicion se prueba con rollback y se confirma aparte. Combina con el `run_query` con rollback ya previsto.
- **Resultado incierto**: si la conexion se corta durante una escritura, el cliente debe inspeccionar el modelo antes
  de reintentar (oakplank). Hoy el mensaje de timeout ya lo sugiere; falta un `request_id` idempotente.
- **Tope de peticiones pendientes** (oakplank: 32): rechazar con mensaje claro en vez de acumular.
- **Paginacion** (`next_offset`, `max_rows`, `column_indices`) para tablas y categorias grandes.
- **Tools nuevas** (ya existen en otros proyectos): `create_grid`, `create_dimensions`, `create_view`,
  `place_view_on_sheet`, `tag_all_rooms/walls`, `export_room_data`, `get_material_quantities`, `get_schedule_rows`,
  `analyze_model_statistics`, `lookup_revit_api`, puertas/ventanas (`create_point_based_element`).
- **Pruebas**: snapshot "golden" de `tools/list` (detecta cambios accidentales de contrato) y pruebas de politica
  (read-only no expone escritura). Los demas proyectos tambien prueban contra Revit real (TUnit / xUnit en Revit).
- **Aviso de seguridad al cargar el add-in** vuelve a salir incluso sin recompilar (tras cierre brusco): firmar la DLL.

> **Alcance (decision del usuario, 2026-12-18):** el MCP solo se usa en la computadora del usuario y en local.
> No se invierte en seguridad multiusuario/red (ACL con otros usuarios, tokens, LAN) ni en distribucion. El pipe
> local con ACL de usuario actual ya es suficiente. Prioridad: fiabilidad y utilidad en el dia a dia.

## Pendiente, por prioridad
1. **Seleccion explicita de instancia** cuando hay varios Revit (hoy: la mas reciente).
2. **Tool de consulta con rollback** (`run_query`): escape hatch de solo lectura que siempre revierte;
   NO marcarla como solo lectura (el script tiene acceso total).
3. **Guias para Claude (skills)**: recetas de modelado (unidades, niveles, muros; escaleras usan
   `StairsEditScope`) como `instructions`/recursos MCP.
4. Mas tools: `export_view_image`, `place_view_on_sheet`, `move_elements`, `create_floor` con huecos,
   puertas/ventanas en muros, `create_room_separation`.
5. Registro de auditoria: guardar en `addin.log` el `change_set` de cada escritura.
6. El `change_set` mezcla ids si una tool toca dos documentos (hoy cada tool toca uno).
7. ~~Verificar la ACL del pipe con un usuario distinto~~ — descartado: el MCP solo corre en la PC del usuario, en local.

## Cierre lento de Revit
Con la version HTTP del add-in, Revit quedo >60 s vivo tras cerrar en una prueba (no se reprodujo despues).
Con el pipe cerro solo en ~6 s. Si reaparece, revisar los hilos del puente en `OnShutdown`.


## Revision (2026-12-18)
6 tools de solo lectura (ver README). Lecciones de la prueba viva: Revit corre con un TEMP propio por sesion (las
exportaciones van a `~/.revit-mcp/exports`); el cuadro envolvente no sirve para detectar duplicados (las uniones de
muros lo recortan) -> se compara tipo+nivel+ubicacion; `ElementIntersectsElementFilter` omite elementos unidos.

## Familias (2026-12-18)
Probado en vivo con 4 .rfa reales de Descargas (WC Gala, lavabo Duravit, WC Kohler, sofa): por nivel y sobre cara de
piso OK. Las de cara se colocan sobre la cara superior del piso o la cara de muro mas cercana. Los .rfa originales
quedan intactos (hash verificado).

## Plomeria (2026-12-18)
Probado en vivo con plantilla Plumbing-Default_Metric: WC Gala -> tuberia 2% -> codo; WC Kohler (conector hacia abajo).
Leccion: Pipe.Create desde conector exige direccion alineada (si no, Revit revierte con un mensaje confuso) -> se valida
antes. El cliente del pipe reintenta 3 s si el pipe desaparece un instante (justo tras un deshacer).

## Documentacion (2026-12-18)
Probado en vivo (docs_live.py). Lecciones: create_sheet sin cajetin => Outline 0x0 (point_mm desde el origen);
tag de muros exige familia de etiqueta cargada (la plantilla solo trae la de habitaciones);
get_element_parameters devuelve {element, parameters}.

## Tablas, alzados, cotas (2026-12-18)
list_schedule_fields crea una tabla temporal y la revierte: DocumentChanged debe ignorar TransactionRolledBack para que
undo_last_action siga valido. La plantilla por defecto ya trae 1 cajetin; los genericos A1.. no estan instalados.

## Ruteo y extras (2026-12-18)
route_pipe: ruta en L con stub, pendiente natural o forzada; si el conector destino esta por encima de la ruta la
tuberia no puede entrar de frente (error explicito). apply_view_template exige mismo tipo de vista (IsValidViewTemplate
por si solo aceptaba una plantilla de alzado en una planta). add_project_parameter usa un archivo de parametros
compartidos temporal (~/.revit-mcp/shared_parameters_mcp.txt) y restaura la ruta original en finally.
