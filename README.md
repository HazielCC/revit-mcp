# revit-mcp (MVP)

Conecta Claude con Revit 2025. Sin pyRevit, sin paquetes de terceros y sin permisos de administrador.

```
Claude Desktop â”€â”€stdio/MCPâ”€â”€> mcp_server/revit_mcp_server.py   (Python, solo stdlib)
                                   â”‚  named pipe local (solo tu usuario de Windows)
                                   â–¼
                    addin/RevitMcp.cs -> RevitMcp.dll          (add-in propio, dentro de Revit)
```

## Arquitectura

Tres capas, cada una en su proceso:

- **Servidor MCP** (mcp_server/revit_mcp_server.py, Python). Habla JSON-RPC con Claude por stdio, un mensaje por linea. Define las 131 herramientas (TOOLS) con su esquema de argumentos y traduce cada llamada en una peticion al add-in. Stdout es solo del protocolo; los logs van a stderr. Protocolos MCP soportados: 2025-06-18, 2025-03-26 y 2024-11-05.
- **Puente** (ddin/RevitMcp.cs, dentro de Revit). Al cargarse, abre un named pipe evit-mcp-<pid>-<nonce> y lo anota en ~/.revit-mcp/instances. Cada conexion recibe una linea JSON {"method", "params"} y responde {"ok", "result"}. Las peticiones se encolan y se ejecutan en un ExternalEvent, porque la API de Revit solo puede usarse en su hilo principal. El pipe solo admite al usuario de Windows que lo creo.
- **Logica por dominio** (ddin/*.cs). Cada archivo agrupa las herramientas de un tema: Plumbing y PipeNetwork (tuberias), Electrical (circuitos y tableros), ArchDocs (planos y cotas), Review (revision del modelo), Sheets (laminas), Families y FamilyMaker (familias .rfa), Materials, Modeling, Documentation, Layers, Exports, Verify, entre otros.

Flujo de una herramienta:

1. Claude llama a una herramienta con sus argumentos.
2. El servidor valida los argumentos y busca la instancia de Revit abierta.
3. Envia el metodo y los parametros por el pipe y espera la respuesta (30 s por defecto; 180 s en operaciones lentas).
4. El add-in ejecuta la operacion sobre el documento activo dentro de Revit.
5. La respuesta vuelve como JSON. Si pasa de 32 KB se recorta para proteger el contexto de Claude.

Estructura del repositorio:

`
mcp_server/   servidor MCP (Python, solo stdlib)
addin/        add-in de Revit (C#) y build.ps1
tests/        pruebas en vivo contra Revit abierto y pruebas del servidor (test_server.py)
profiles/     perfiles de plantillas de proyecto
tools/        utilidades (familykit.py)
`
## Dependencias (todas ya presentes en el equipo)
| Para | Se usa | Instalado |
|---|---|---|
| Servidor MCP | Python 3.12, solo libreria estandar | si |
| Compilar el add-in | `csc.exe` (Roslyn) de Visual Studio Build Tools | si |
| Ejecutar el add-in | Runtime .NET 8 que trae Revit 2025 (`System.Text.Json`, `System.IO.Pipes`) | si |

El add-in solo referencia `RevitAPI`, `RevitAPIUI` y ensamblados del runtime .NET 8.

## Compilar
```powershell
powershell -ExecutionPolicy Bypass -File addin\build.ps1
```
Genera `addin\bin\RevitMcp.dll` y `addin\bin\RevitMcp.addin`. Con Revit cerrado si ya cargo la DLL.

## Instalar (sin administrador)
1. Copia `addin\bin\RevitMcp.addin` a `%APPDATA%\Autodesk\Revit\Addins\2025\`
   (hazlo desde tu propia terminal o el Explorador, no desde una app empaquetada).
2. Abre Revit 2025 con un proyecto. Revit preguntara si confias en el add-in: "Cargar siempre" si lo reconoces.
3. Claude Desktop, `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "revit": {
      "command": "C:\\Users\\TU_USUARIO\\AppData\\Local\\Programs\\Python\\Python312\\python.exe",
      "args": ["-I", "<RUTA_REVIT_MCP>\\mcp_server\\revit_mcp_server.py"]
    }
  }
}
```

No hay token ni puerto que configurar: el servidor MCP encuentra solo el Revit abierto.

## Tools (131)
Lectura: `get_context`, `get_project_info`, `list_levels`, `list_views`, `list_sheets`, `list_wall_types`,
`list_floor_types`, `get_selection`, `get_elements_by_category`, `get_element_parameters`.
Escritura: `set_parameter`, `select_elements`, `delete_elements` (exige `confirm=true`, max. 50),
`create_level`, `create_wall`, `create_sheet`, `create_floor`, `create_room`, `batch_execute`.

- **Ruteo y extras:**
  - `route_pipe`: rutea AUTOMATICAMENTE una tuberia entre dos conectores libres (aparato->bajante, etc.): sale en la
    direccion del conector, recorre en L y entra de frente, con codos. Pendiente calculada entre las cotas (error claro
    si es insuficiente) o forzada con `slope_percent`, cerrando con un tramo vertical en bajantes. Un solo deshacer.
  - `connect_branch`: ramal en T al centro de otra tuberia (la parte en dos y coloca el accesorio).
  - `create_grid` y `create_dimension` entre rejillas; `add_project_parameter` (parametros de proyecto de texto,
    entero, numero, longitud o si/no, por instancia o tipo; no toca tu archivo de parametros compartidos).
  - `list_links` / `link_revit_file` (el vinculado solo se lee), `duplicate_view`, `list_view_templates`,
    `apply_view_template`.
  - `review_model` avisa de tuberias sanitarias horizontales con menos de 1 % de pendiente.
- **Materiales y 3D:** `list_materials`, `create_material` (color/brillo/transparencia), `create_type_with_material`
  (tipo de muro o piso de una capa con ese material), `create_view_3d`, `set_view_style` y `create_mesh_shape` (geometria libre: caras planas con material, hasta 4000 por llamada).
- **Tablas, alzados y cotas:**
  - `list_schedule_fields` / `create_schedule` / `get_schedule_data`: crea tablas de planificacion de una categoria
    (campos, orden, filtros de texto), lee su contenido y colocalas en laminas con `place_view_on_sheet`.
  - `create_elevation`: 1-4 alzados desde un punto de una planta.
  - `create_dimension`: cota entre dos muros rectos paralelos (cara a cara) en una planta.
  - `create_sheet` admite `title_block` (cajetin cargado; ver `list_types` con categoria TitleBlocks). Esta instalacion
    de Revit solo trae cajetines de prefabricado: carga el tuyo con `load_family`.
- **Documentacion y tipos:**
  - `list_types`: tipos de una categoria (muros, pisos, puertas...). Sus parametros se leen con
    `get_element_parameters` y se cambian con `set_parameter` usando el id del TIPO (afecta a todas las instancias).
  - `place_view_on_sheet`: coloca una vista en una lamina (`point_mm`; sin cajetin se mide desde el origen).
  - `create_section`: seccion vertical a lo largo de una linea (mira a la izquierda de start->end). Se ve con
    `export_view_image`.
  - `tag_elements`: etiqueta elementos en una vista (habitaciones siempre; otras categorias necesitan su familia de
    etiqueta cargada).
  - `measure_distance`: separacion entre dos elementos (huecos por eje, centros y distancia entre ejes de muros/tuberias).
  - `export_quantities_csv`: cantidades a CSV (`;`, UTF-8, no sobrescribe; por defecto en `~/.revit-mcp/exports`).
- **Plomeria y cantidades:**
  - `list_pipe_types`: tipos de tuberia y de sistema (sanitario, agua fria...). Necesita una plantilla de plomeria
    (p. ej. `C:\ProgramData\Autodesk\RVT 2025\Templates\English\Plumbing-Default_Metric.rte` en `create_project`).
  - `list_connectors`: conectores MEP de un aparato o tuberia (indice, direccion, diametro, a que esta conectado).
  - `create_pipe`: por puntos o desde el conector de un aparato, con `slope_percent` (desague) y diametro. Desde un
    conector la tuberia debe salir en la direccion que este apunta (si no, el error indica como).
  - `connect_pipes`: une tuberia-tuberia o tuberia-aparato (conexion directa, union o codo).
  - `get_quantities`: cantidad, area, volumen y longitud por tipo o nivel de una categoria.
  - `create_wall_loop`: muros siguiendo un poligono en una sola operacion (un solo deshacer).
- **Familias:**
  - `list_families`: familias cargadas con sus tipos (ids), categoria y forma de colocacion; filtra por categoria
    (tambien en espanol) o parte del nombre.
  - `load_family`: carga un `.rfa` local (ruta absoluta; el archivo no se modifica; si ya estaba cargada no la
    sobrescribe). Exige `backup_project` en proyectos existentes.
  - `place_family_instance`: coloca un tipo en `point` [x, y] (m) sobre un nivel, con `elevation_m` y `rotation_deg`.
    Soporta familias por nivel, en muro (`host_id` = muro) y sobre cara (`host_id` = piso -> cara superior, o muro).
    Funciona tambien dentro de `batch_execute`.
- **Revision** (solo lectura, no cambian el modelo):
  - `review_model`: revision automatica con hallazgos por gravedad, cada uno con **sugerencia** e ids: advertencias,
    habitaciones sin colocar / no cerradas / numeros repetidos / diminutas, elementos duplicados, muros < 10 cm,
    niveles sin planta o repetidos, laminas vacias, vistas fuera de laminas, aparatos con conectores sin conectar,
    familias in situ.
  - `get_warnings`: advertencias de Revit agrupadas por tipo.
  - `check_clashes`: interferencias entre dos categorias con la geometria real y el volumen de cruce (m3). Acepta
    nombres en espanol (Muros, Pisos, Tuberias, Aparatos sanitarios...). Los elementos que Revit une entre si
    (muros en T o en cruz) no cuentan: la union es intencional.
  - `inspect_element`: ficha de un elemento (nivel, ubicacion, tamano, anfitrion, conectores abiertos, parametros
    vacios) y una lista de problemas probables.
  - `compare_expected`: contrasta el modelo con cifras de los planos (areas de habitaciones con tolerancia y conteos
    por categoria/tipo): ok / diferencia / falta.
  - `export_view_image`: exporta una vista como PNG y Claude la **ve** (para compararla con planos o fotos).
    Las imagenes pasan por `~/.revit-mcp/exports` y se borran tras enviarse.
- **Proteccion** (pensada para tus proyectos reales):
  - `backup_project`: copia del `.rvt` guardado a `<carpeta>\_mcp_backups` (o `folder`), con fecha y hora; nunca
    sobrescribe ni toca "Recientes". **Las tools de escritura se niegan en un proyecto que ya existe en disco hasta
    que se haga** (los proyectos creados por `create_project` quedan exentos).
  - `undo_last_action`: deshace la ultima accion del MCP (un `batch_execute` entero cuenta como una). Se niega si lo
    ultimo que cambio el modelo lo hiciste tu.
  - **Solo lectura:** con `REVIT_MCP_READ_ONLY=1` en el `env` del servidor solo se listan las tools de consulta,
    abrir, copia, seleccion y cerrar sin guardar.
- `batch_execute`: 1 a 50 operaciones (`create_*`, `set_parameter`, `delete_elements` con `confirm`) como una unidad
  todo-o-nada con un solo paso de deshacer. Una operacion puede usar el resultado de otra anterior: `"$0.id"`.

- `create_floor`: contorno de 3 a 200 puntos `[x, y]` en metros (se cierra solo); rechaza contornos que se
  cruzan o sin area. Devuelve el area en m2. Admite `holes` (huecos dentro del piso); sin curvas por ahora.
- `create_room`: con `point` crea una habitacion en el recinto cerrado que lo contiene (`name`/`number`
  opcionales; avisa si ya hay una o si el punto no esta cerrado). Sin `point` crea una en cada recinto cerrado
  que aun no tenga. Devuelve area en m2.
Proyectos (no hace falta tocar la interfaz): `open_project` (.rvt), `create_project` (plantilla por defecto o
`.rte`; guarda en `path`, nunca sobrescribe), `close_project` (exige `confirm=true` y `save` explicito;
`save=false` descarta cambios). Las rutas deben ser absolutas y locales. El documento activo se cierra con el
comando "Cerrar" de Revit (la API no lo permite); con `save=false` el add-in responde "No" al aviso de guardado.

Las medidas de creacion van en **metros** (no dependen de las unidades del proyecto).
Todas las tools (menos `get_context`) aceptan `document` (titulo o ruta) para actuar sobre un proyecto
abierto que no sea el activo; `get_context` los lista. Seleccion solo funciona en el activo.

## Avisos del add-in
Cada respuesta puede traer un 2o bloque "Avisos de Revit" con: `dialogs_dismissed` (dialogos de Revit
respondidos "No"), `guards_triggered` (guardado/cierre cancelado) y `change_set` (ids anadidos,
modificados y eliminados). Si Revit tiene un dialogo modal abierto, la tool devuelve `revit_busy` en ~2 s.

## Varias instancias de Revit
Cada add-in crea un pipe `revit-mcp-<pid>-<nonce>` y lo registra en `~/.revit-mcp/instances/<pid>.json`
(se borra al cerrar Revit). El servidor MCP usa la instancia viva mas reciente; `REVIT_MCP_PIPE` la fuerza.
Si Revit se cierra a la fuerza el archivo se queda: no estorba, solo se consultan los pipes que existen.

## Tiempos de espera
25 s para operaciones normales y 170 s para las lentas (abrir, guardar, copiar, exportar, lotes, revision...; lista
`SlowMethods` en `RevitMcp.cs` y `SLOW_TOOLS` en Python, deben coincidir). `REVIT_MCP_TIMEOUT` fija un valor unico en Python.

## Pruebas
`python tests/test_server.py` â€” servidor MCP contra un Revit simulado por named pipe
(no requiere Revit; solo Windows).

## Seguridad
- Sin puerto TCP: nada escucha en la red ni en el cortafuegos.
- El pipe solo admite a tu usuario de Windows y rechaza conexiones de red (ACL creada por el add-in);
  esa ACL es la autenticacion. Cualquier proceso que corra como tu esta dentro de la frontera de confianza.
- El nombre del pipe lleva un nonce aleatorio de 128 bits; el cliente solo abre nombres con esa forma exacta.
- Peticiones de maximo 1 MB, lectura con tiempo limite; borrar exige `confirm=true`.
- Todo cambio va en una `Transaction` (Ctrl+Z). Registro en `%USERPROFILE%\.revit-mcp\addin.log`.

## Estado
- Servidor MCP: 25 pruebas automaticas.
- Add-in C#: **probado dentro de Revit 2025 real** por pipe (tools, `revit_busy`, `change_set`, dialogos,
  descubrimiento de instancia, cierre limpio de Revit). Ver ROADMAP.md para lo pendiente.
- Carpeta `extension/` (version pyRevit) obsoleta: puede borrarse.
- `%USERPROFILE%\.revit-mcp\token.txt` ya no se usa: puede borrarse.

## Pruebas
- `python tests/test_server.py` â€” contra un Revit simulado (sin Revit; valida protocolo y argumentos).
- `python tests/integration_live.py` â€” 18 pruebas contra **Revit 2025 real** (proyectos temporales; no toca tus
  archivos; cierra todo sin guardar). Requiere Revit abierto, con el add-in y sin documentos. `-k texto` filtra.
- `python tests/regresion_live.py` â€” comprueba en Revit real los errores corregidos el 26-dic-2026 (deshacer tras
  simular o exportar, unidades de `set_parameter`, alturas de muros, columnas y ventanas en niveles altos).
- `python tests/resilience_live.py` â€” cierra Revit a la fuerza y comprueba que el mismo servidor se reconecta
  al reabrirlo. Solo con Revit sin trabajo tuyo abierto.

**Ojo con "Recientes":** las pruebas vivas crean ~15 proyectos temporales y Revit los anota en la lista de
archivos recientes (empujando los tuyos). Ejecutalas solo cuando haga falta y, al terminar, con Revit cerrado,
corre `python tests/clean_recent.py` (quita solo esas entradas, hace copia de `Revit.ini`).

### Notas: cortes, materiales y mallas (ejemplo de prueba)
- `create_section` (scale, detail_level, style), `set_elements_visibility`, `create_material`, `create_type_with_material`, `create_mesh_shape`, `create_view_3d`, `set_view_style`.
- El plano de corte de una secciÃ³n estÃ¡ en `Origin + Min.Z*BasisZ`.
- Las mallas (DirectShape no cerrado) no se cortan; usar `mode: solid` con cascarones cerrados.
- Corte escalonado: la API de Revit no permite crear quiebres; se crea el corte recto y se usa "Dividir segmento" en la UI.

### Novedades (97 herramientas, antes de la arquitectura de vivienda)
- **Capas y anotaciÃ³n:** `create_layered_type` (muros/pisos multicapa), `list_fill_patterns` y `cut_pattern` en `create_material`, `create_text_note`.
- **Entrega:** `export_document` (PDF/DWG/IFC), `layout_sheet` (varias vistas en una lÃ¡mina).
- **Modelado:** `move_elements`, `copy_elements`, `rotate_elements`, `create_column`, `create_roof`, `create_stairs`, `import_cad`.
- **Seguridad:** `dry_run: true` en cualquier herramienta de escritura (ejecuta y revierte), `verify_elements`.
- **RevisiÃ³n:** nuevos chequeos en `review_model`; `snapshot_model` y `compare_snapshots` para ver quÃ© cambiÃ³.
- **Perfiles:** `list_profiles` y `apply_profile` (carpeta `profiles/`, formato JSON con `steps`).

Pruebas: `python tests/test_server.py` (sin Revit) y `python tests/features_live.py` (con Revit abierto y sin documentos; crea un proyecto temporal; luego `python tests/clean_recent.py`).

### Crear familias (.rfa) sin ejecutar codigo libre
Herramientas estructuradas: `list_family_templates`, `create_family` (abre una familia nueva desde una plantilla), `add_family_box` (caja **parametrica** centrada con `Ancho`, `Fondo` y `Altura`), `add_family_extrusion` (rectangulo, circulo o poligono), `add_family_revolve`, `add_family_parameter`, `add_family_type` (variantes de tamano), `get_family_info` y `save_family` (con `load_into` la carga en un proyecto abierto). Las familias nuevas no se sobrescriben. Prueba viva: `python tests/family_live.py` (crea archivos temporales; luego cerrar Revit y `python tests/clean_recent.py`).

#### Familias parametricas avanzadas
- `add_family_block`: caja o cilindro cuyo **tamano, posicion del centro y cota** son un numero o el nombre de un parametro (`"-PataX"` = lado negativo). Con esto se arman mesas, sillas, bancos o mesas redondas cuyas piezas siguen a los parametros al cambiar de tipo. `solid: false` crea vacios (agujeros).
- **Formulas:** `add_family_parameter` con `formula`, y `set_family_formula`. Se validan antes de enviarlas a Revit (parametros inexistentes, formulas circulares). Escribe decimales como cocientes (`1/2`) o con unidades (`40 mm`).
- `add_family_sweep` (barrido de un perfil por un recorrido), `add_family_blend` (fusion entre dos perfiles), `set_family_type` (cambia el tipo actual para comprobar la geometria) y `get_family_info` con tamano total y centro de cada forma.
- Notas tecnicas descubiertas probando en Revit: un circulo no se puede amarrar a planos de referencia; se usan dos semicirculos con extremos alineados y cota de diametro. El perfil de un barrido se dibuja en coordenadas locales (x horizontal, y vertical). Las fusiones con circulos necesitan dos semicirculos por perfil.
- Pruebas: `python tests/family_complex_live.py` (mesa, silla, mesa redonda, barandal, pedestal, vacio, errores).


### Arquitectura de vivienda (108 herramientas)
Se probo levantar una casa completa en Revit real (`python tests/casa_live.py`: 25 pasos, todos pasan): niveles, muros exteriores e interiores,
puertas y ventanas, tres habitaciones con areas comprobadas, pisos, cubierta, escalera, y despues editarla.
- **Editar muros:** `modify_wall` (mover inicio/fin, altura, desfase de base, voltear; las uniones y las puertas alojadas siguen al muro),
  `change_element_type` (tipo de muro/piso/puerta/cubierta...), `mirror_elements`, ademas de `move_elements`, `copy_elements`, `rotate_elements`,
  `delete_elements` y `undo_last_action`. `rotate_elements` suelta las uniones de los muros que gira (lo avisa en `note`).
- **Muros curvos:** `create_wall` con `mid` (punto por donde pasa el arco).
- **Pisos, techos y vanos:** `create_floor` con `holes`, `create_floor_opening` (hueco en piso/cubierta/cielo, p. ej. para la escalera),
  `create_ceiling` (cielo raso a una altura), `create_wall_opening` (vano rectangular sin puerta, con antepecho).
- **Cubiertas:** `create_roof` con `sloped_edges` (lados con pendiente): dos lados opuestos = a dos aguas; sin la lista = a cuatro aguas.
- **Escalera y barandal:** `create_stairs` ajusta el tramo a (contrahuellas - 1) huellas para que cierre exacto con el nivel superior
  (antes Revit avisaba que no llegaba); la respuesta trae `end_used`. `create_railing` crea un barandal por una trayectoria.
  `stairs_type` elige el tipo de escalera (tambien en `create_stairs_path`) y la respuesta trae en `railings` los barandales que Revit pone solo,
  uno por lado. `create_stairs_railing` los cambia: `side` `left`/`right` (viendo hacia arriba) o `both`, `railing_type` y `replace: true` para quitar los que ya habia.
- **Puertas y ventanas:** `create_opening_family` crea de una vez una familia de puerta o ventana propia con los tamanos que pidas, desde la plantilla
  de Revit (este equipo no tiene biblioteca de puertas/ventanas), la guarda en `~/.revit-mcp/families/` y la carga en el proyecto; devuelve los
  `type_id` para `place_family_instance` (con `host_id` del muro). Probado: el hueco en el muro corresponde al tamano. `flip_element` cambia la mano y
  la cara de apertura.
- **Muros cortina:** `create_curtain_wall` (recto, `columns` x `rows` paneles iguales; tambien con los tipos `Storefront` y `Exterior Glazing`,
  que traen rejilla y montantes propios). Dato de la API: `AddGridLine(isUGridLine=true)` crea lineas HORIZONTALES (se ubican por altura) y `false`
  las verticales; con el mismo valor de altura la segunda devuelve `null` en silencio.
- **Escaleras con descanso:** `create_stairs_path` en L (3 puntos) o en U (4 puntos): dos tramos y un descanso. El descanso es el automatico de Revit
  (`landing_kind` `automatico`), que queda unido a los tramos y permite barandales; en L los tramos se separan 2 mm en la esquina porque si se tocan
  Revit no lo admite. Si no se puede, el descanso se dibuja (`dibujado`), `landing_note` dice por que y esa escalera queda sin barandal. Las contrahuellas las fija Revit por la altura; los tramos se reparten
  en proporcion a su longitud y la respuesta trae las coordenadas reales. Verificado en planta y en 3D, tambien con base
  en el nivel 2. En L, Revit avisa que el barandal interior no es continuo en la esquina (es un aviso, el barandal si se crea).
- **Lo que sigue sin existir:** puertas/ventanas dentro de muros cortina, muros cortina curvos, escaleras de mas de dos tramos o curvas, rampas,
  cubiertas con formas libres (mansardas, tragaluces), terreno/topografia y calculo de estructura. Calidad de planos de construccion y renders: sin verificar.
- Pruebas: `python tests/casa_live.py` y `python tests/puerta_live.py` (con Revit abierto y sin documentos; luego `python tests/clean_recent.py`).

### Instalacion electrica (118 herramientas)
Probado en Revit 2025 con `python tests/electrico_live.py` (Revit abierto y sin documentos): todo OK. Usado en un departamento real: 65 elementos, 11 circuitos y 3 laminas.
- `create_electrical_family`: familia con caja, simbolo de planta y conector (luminarias, contactos, apagadores, minisplit, tablero), basada en nivel.
- `setup_panel` -> `create_circuit` -> `list_circuits` / `create_panel_schedule`: sistema 220/127 V, circuitos con interruptor, cargas por fase y cuadro.
- `create_drafting_view` + `draw_detail_lines` + `create_text_note` (tamano, alineacion, giro y ancho): diagrama unifilar y rotulos.
- `create_titleblock_family`: cajetin de cualquier tamano (solo contorno; la API no deja crear etiquetas).
- `configure_view`: escala, recorte, disciplina, corte y categorias ocultas de una vista; `place_view_on_sheet` gira la vista y coloca cuadros de tablero.
- `export_view_image` no encuadraba si la vista tenia caja de referencia o plantilla (Revit ignora el recorte sin avisar); ahora se sueltan durante la exportacion.
- El cuadro de tablero nativo suma la carga conectada SIN factores de demanda (salen mas amperes que en el calculo) y usa la plantilla que traiga el proyecto (en ingles y con 42 espacios en las de fabrica).
- No calcula demanda, calibres ni caida de tension: eso se hace fuera y lo revisa quien firma.

### Instalacion hidrosanitaria (122 herramientas)
Probado en Revit 2025 con `python tests/red_live.py` (Revit abierto y sin documentos): todo OK. Usado en un departamento real: 90 tubos, 80 piezas y 4 laminas.
- `create_pipe_network`: de una lista de tramos (inicio, fin, diametro, sistema) a tuberia unida con codos, T, cruces, reducciones e Y. Parte los tramos donde llega un ramal. Si un punto no se puede unir no deja nada; `allow_unjoined` lo coloca y dice cual fallo. Tambien informa las reducciones que Revit agrega solo.
- `create_pipe_wye_family`: Y o T inclinada (30 a 89 grados). Hace falta para el drenaje: la T de Revit solo acepta ~90 grados y con 2 % de pendiente ya la rechaza.
- `configure_pipe_system`: sistema con color, abreviatura, tipo de linea y grosor. `calculate_flow: false` apaga el calculo de flujo de Revit y sus avisos.
- `set_elements_graphics`: color, grosor y tipo de linea por elemento en una vista. `configure_view` admite `bottom_height_m` para ver la tuberia bajo el piso.
- `check_clashes` ya no cuenta el haz de luz de las luminarias como si fuera un objeto.
- No calcula gastos, presiones ni pendientes: eso se hace fuera y lo revisa quien firma. No abras un proyecto en los primeros ~10 s de Revit: una vez se cerro solo mientras seguia cargando.

### Planos arquitectonicos (131 herramientas)
Probado en Revit 2025 con `python tests/planos_live.py` (Revit abierto y sin documentos): todo OK. Usado en un departamento real: 6 laminas con espacios, cotas, niveles, 4 cortes, 4 fachadas y una escalera exterior.
- `create_room_separation`: lineas que separan espacios abiertos; `tag_elements` acepta el punto y el tipo de cada etiqueta, tambien en cortes.
- `create_dimension_chain`: cadena de cotas en metros por coordenadas (`at`): busca la cara de muro, losa, vano o escalera (o una linea de detalle) en cada una y falla si no la encuentra.
- `create_spot_elevation`: nivel de piso (N.P.T.) en plantas y cortes; con `on_levels` rotula en metros las lineas de nivel. `set_level_extents` recorta esas lineas solo en una vista.
- `edit_floor_boundary`: cambia el contorno de una losa con el mismo numero de lados (en losas estructurales no admite otro: borrar la linea que da la direccion cerro Revit de golpe).
- `join_elements`: une losas y muros y elige cual corta. `set_elements_graphics` admite `cut_fill`.
- `create_schedule` admite encabezados, anchos, total, tamano de letra y `metric_decimals`. Revit deja un renglon vacio bajo el encabezado y la API no lo quita.
- `replace_text`: corrige una nota ya colocada. `extract_family`: guarda una familia del proyecto como .rfa.
- `configure_view.rotate_deg` gira una planta dentro de su recorte. En cortes, los puntos de `create_text_note` y `draw_detail_lines` se miden desde la esquina inferior izquierda de la vista.
- No revisa el reglamento de construccion: alturas, ventilacion y barandales los comprueba quien firma.
