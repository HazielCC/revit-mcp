#!/usr/bin/env python3
"""Servidor MCP para Revit. Solo libreria estandar de Python (0 dependencias).

Habla MCP por stdio (JSON-RPC, un mensaje por linea) con Claude y traduce cada
tool a una peticion por named pipe local al add-in C# que corre dentro de Revit.
Nada de esto toca la API de Revit directamente.

Variables de entorno (todas opcionales):
  REVIT_MCP_PIPE           nombre del pipe a usar (def: se descubre en ~/.revit-mcp/instances)
  REVIT_MCP_INSTANCES_DIR  carpeta de archivos de instancia
  REVIT_MCP_TIMEOUT        segundos de espera (def: 30; 180 en operaciones lentas: abrir, exportar, lotes...)

IMPORTANTE: stdout es SOLO para el protocolo. Todo log va a stderr.
"""
import base64
import errno
import json
import os
import re
import sys
import threading
import time

SERVER_NAME = "revit-mcp"
SERVER_VERSION = "0.1.0"
SUPPORTED_PROTOCOLS = ["2025-06-18", "2025-03-26", "2024-11-05"]  # mas nueva primero

DEFAULT_INSTANCES_DIR = os.path.join(os.path.expanduser("~"), ".revit-mcp", "instances")
NOTICE_KEYS = ("dialogs_dismissed", "guards_triggered", "change_set")  # avisos del add-in para Claude
MAX_RESULT_CHARS = 32_768  # protege el contexto de Claude (limite inline razonable)


def log(*args):
    print("[revit-mcp]", *args, file=sys.stderr, flush=True)


class ToolError(Exception):
    """Error 'esperado' que se devuelve a Claude como resultado con isError."""


# --------------------------------------------------------------------------
# Definicion de tools
# --------------------------------------------------------------------------
def _obj(props=None, required=None):
    return {
        "type": "object",
        "properties": props or {},
        "required": required or [],
        "additionalProperties": False,
    }


_ID = {"type": "integer", "minimum": 0, "description": "ElementId de Revit"}
_POINT3 = {"type": "array", "items": {"type": "number", "minimum": -10000, "maximum": 10000}, "minItems": 3, "maxItems": 3, "description": "[x, y, altura] en metros"}
_LIMIT = {"type": "integer", "minimum": 1, "maximum": 500, "description": "Maximo de resultados (def. 100)"}
_POINT = {
    "type": "array",
    "items": {"type": "number", "minimum": -10000, "maximum": 10000},
    "minItems": 2,
    "maxItems": 2,
    "description": "[x, y] en metros",
}

TOOLS = [
    {
        "name": "get_project_info",
        "description": "Informacion del proyecto abierto en Revit: titulo, ruta, version, vista activa.",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_levels",
        "description": "Lista los niveles del proyecto con su elevacion (pies y metros).",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_views",
        "description": "Lista las vistas del proyecto (sin plantillas de vista).",
        "inputSchema": _obj({"limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_sheets",
        "description": "Lista las laminas del proyecto (numero y nombre).",
        "inputSchema": _obj({"limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "get_selection",
        "description": "Devuelve los elementos seleccionados actualmente en Revit.",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "get_elements_by_category",
        "description": (
            "Lista elementos (instancias, no tipos) de una categoria. 'category' acepta el "
            "nombre corto ('Walls', 'Doors', 'Windows', 'Floors', 'Rooms') o el BuiltInCategory "
            "completo ('OST_Walls')."
        ),
        "inputSchema": _obj(
            {"category": {"type": "string", "minLength": 1, "description": "Ej.: Walls, Doors, OST_Windows"}, "limit": _LIMIT},
            ["category"],
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "get_element_parameters",
        "description": "Devuelve todos los parametros de un elemento (nombre, tipo, valor, solo-lectura).",
        "inputSchema": _obj({"element_id": _ID}, ["element_id"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "set_parameter",
        "description": (
            "Modifica un parametro de un elemento. CUIDADO con las unidades: un numero sin unidad se "
            "interpreta en las unidades de VISUALIZACION del proyecto (en un proyecto en milimetros, "
            "'4.5' son 4.5 mm, no 4.5 m). Lee antes el valor actual con get_element_parameters para ver "
            "la unidad, o incluye la unidad en el texto (ej. '4.5 m'). Se puede deshacer con Ctrl+Z."
        ),
        "inputSchema": _obj(
            {
                "element_id": _ID,
                "name": {"type": "string", "minLength": 1, "description": "Nombre exacto del parametro"},
                "value": {"description": "Nuevo valor (texto, numero o booleano)"},
            },
            ["element_id", "name", "value"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True},
    },
    {
        "name": "select_elements",
        "description": "Selecciona elementos en la interfaz de Revit (reemplaza la seleccion actual).",
        "inputSchema": _obj(
            {"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 500}},
            ["element_ids"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True},
    },
    {
        "name": "delete_elements",
        "description": (
            "ELIMINA elementos del modelo (max. 50 por llamada). Requiere confirm=true y solo debe "
            "usarse tras confirmar con el usuario. Se puede deshacer con Ctrl+Z en Revit."
        ),
        "inputSchema": _obj(
            {
                "element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 50},
                "confirm": {"type": "boolean", "description": "Debe ser true"},
            },
            ["element_ids", "confirm"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": True, "idempotentHint": False},
    },
    {
        "name": "get_context",
        "description": (
            "Lista los documentos abiertos en Revit (titulo, ruta, cual es el activo). Usalo cuando haya "
            "varios proyectos abiertos y pasa luego su titulo en el parametro 'document' de otras tools."
        ),
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_wall_types",
        "description": "Lista los tipos de muro disponibles (nombre, ancho en metros) para usar en create_wall.",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_level",
        "description": (
            "Crea un nivel. La elevacion va en METROS (no depende de las unidades del proyecto). "
            "Falla si ya existe un nivel con ese nombre. Se puede deshacer con Ctrl+Z."
        ),
        "inputSchema": _obj(
            {
                "elevation_m": {"type": "number", "minimum": -10000, "maximum": 10000, "description": "Elevacion en metros"},
                "name": {"type": "string", "minLength": 1, "description": "Nombre del nivel (opcional)"},
            },
            ["elevation_m"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "create_wall",
        "description": (
            "Crea un muro recto entre dos puntos [x, y] en METROS, sobre un nivel (usa list_levels para el "
            "level_id). 'height_m' y 'wall_type' (nombre exacto de list_wall_types) son opcionales. "
            "Con 'mid' (un punto [x, y] por donde pasa el arco) el muro es curvo. "
            "Se puede deshacer con Ctrl+Z."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "start": _POINT,
                "end": _POINT,
                "mid": _POINT,
                "height_m": {"type": "number", "minimum": 0.01, "maximum": 1000, "description": "Altura en metros (def. 3)"},
                "wall_type": {"type": "string", "minLength": 1, "description": "Nombre exacto del tipo de muro"},
            },
            ["level_id", "start", "end"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "list_floor_types",
        "description": "Lista los tipos de piso disponibles (nombre, espesor en metros) para usar en create_floor.",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_floor",
        "description": (
            "Crea un piso/losa sobre un nivel a partir de un contorno: lista de puntos [x, y] en METROS (3 a 200, "
            "en orden, el contorno se cierra solo; no puede cruzarse). 'floor_type' (nombre exacto de "
            "list_floor_types) es opcional. 'holes' = lista de contornos [[x, y], ...] de huecos que deben quedar dentro del piso (hasta 50). Pisos curvos no estan soportados. Se puede deshacer con Ctrl+Z."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "boundary": {"type": "array", "items": _POINT, "minItems": 3, "maxItems": 200,
                             "description": "Puntos [x, y] en metros, en orden"},
                "floor_type": {"type": "string", "minLength": 1, "description": "Nombre exacto del tipo de piso"},
                "holes": {"type": "array", "maxItems": 50, "items": {"type": "array", "items": _POINT, "minItems": 3, "maxItems": 200}},
            },
            ["level_id", "boundary"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "create_room",
        "description": (
            "Crea habitaciones sobre un nivel. Con 'point' [x, y] en metros crea UNA en el recinto que contiene ese "
            "punto (debe estar cerrado por muros u otros limites de habitacion; 'name' y 'number' opcionales). "
            "Sin 'point' crea automaticamente una habitacion en CADA recinto cerrado que aun no tenga (sin name/number). "
            "Devuelve area en m2. Se puede deshacer con Ctrl+Z."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "point": _POINT,
                "name": {"type": "string", "minLength": 1, "description": "Nombre de la habitacion (solo con 'point')"},
                "number": {"type": "string", "minLength": 1, "description": "Numero de la habitacion (solo con 'point')"},
                "height_m": {"type": "number", "minimum": 0.5, "maximum": 30, "description": "Altura libre: para que la etiqueta salga tambien en cortes (solo con 'point')"},
                "base_offset_m": {"type": "number", "minimum": -10, "maximum": 10, "description": "Desfase de la base respecto al nivel; Revit no admite que quede arriba de la altura de calculo del nivel (normalmente 0) (solo con 'point')"},
            },
            ["level_id"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "batch_execute",
        "description": (
            "Ejecuta varias operaciones de escritura como UNA sola unidad: todo o nada (si una falla se revierte "
            "todo) y un unico Ctrl+Z en Revit. 'operations' es una lista (1 a 50) de {tool, arguments}; tools "
            "admitidas: las de BATCH_TOOLS (create_*, set_parameter, delete_elements con confirm=true, move/copy/"
            "rotate_elements, place_family_instance...). En el editor de familias admite add_family_block/box/"
            "extrusion/revolve/sweep/blend, add_family_parameter, set_family_formula, add_family_type y "
            "set_family_type: USALO para modelar muchas piezas de una familia en una sola llamada (mucho mas "
            "rapido que una llamada por pieza). Un argumento puede referirse al resultado de una operacion anterior con el texto "
            "'$N.campo' (N = posicion desde 0), ej. '$0.id' para el id del nivel creado en la operacion 0. "
            "Todas las operaciones actuan en el mismo documento (el 'document' de esta llamada)."
        ),
        "inputSchema": _obj(
            {"operations": {"type": "array", "minItems": 1, "maxItems": 50, "items": {"type": "object"},
                            "description": "Lista de {tool, arguments}"}},
            ["operations"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": True, "idempotentHint": False},
    },
    {
        "name": "create_sheet",
        "description": "Crea una lamina vacia con numero y nombre (el numero debe ser unico). Con 'title_block' (nombre o parte del nombre; ver list_types category TitleBlocks) lleva cajetin; sin el, queda sin cajetin.",
        "inputSchema": _obj(
            {
                "number": {"type": "string", "minLength": 1, "description": "Numero de lamina, ej. A-101"},
                "name": {"type": "string", "minLength": 1, "description": "Nombre de la lamina"},
                "title_block": {"type": "string", "minLength": 1, "description": "Cajetin cargado, por nombre"},
            },
            ["number", "name"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "route_pipe",
        "description": (
            "Rutea AUTOMATICAMENTE una tuberia entre dos conectores libres ('from' y 'to' = {element_id, "
            "connector_index?}; aparato->tuberia, aparato->aparato...). Sale del origen en la direccion de su conector "
            "(stub_m, def. 0.2), recorre en L (primero x; 'first_axis': 'y' para al reves) y entra de frente al destino, "
            "con codos. Pendiente: sin 'slope_percent' se calcula entre las cotas de los conectores (error si es menor "
            "que 'min_slope_percent', def. 0.5); con 'slope_percent' (ej. 2) el tramo horizontal cae a ese ritmo y, si el "
            "destino es vertical (bajante), cierra con un tramo vertical. Todo en una sola operacion (un deshacer)."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "from": {"type": "object", "description": "{element_id, connector_index?}"},
                "to": {"type": "object", "description": "{element_id, connector_index?}"},
                "slope_percent": {"type": "number", "minimum": 0, "maximum": 50},
                "min_slope_percent": {"type": "number", "minimum": 0, "maximum": 50},
                "stub_m": {"type": "number", "minimum": 0.02, "maximum": 30},
                "first_axis": {"type": "string", "enum": ["x", "y"]},
                "diameter_mm": {"type": "number", "minimum": 5, "maximum": 2000},
                "pipe_type": {"type": "string", "minLength": 1},
            },
            ["level_id", "from", "to"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "connect_branch",
        "description": (
            "Conecta una tuberia de ramal al CENTRO de otra mediante una T: parte la principal en el punto y coloca el "
            "accesorio. El extremo libre de 'branch_pipe' debe estar sobre el eje de 'main_pipe' (tolerance_mm, def. 10). "
            "Si cae en un extremo, usa connect_pipes."
        ),
        "inputSchema": _obj({"branch_pipe": _ID, "main_pipe": _ID, "tolerance_mm": {"type": "number", "minimum": 0.1, "maximum": 500}}, ["branch_pipe", "main_pipe"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_grid",
        "description": "Crea una rejilla (eje) entre dos puntos [x, y] en metros, con nombre opcional unico. Se pueden acotar con create_dimension.",
        "inputSchema": _obj({"start": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"}, "end": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"}, "name": {"type": "string", "minLength": 1}}, ["start", "end"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_project_parameter",
        "description": (
            "Agrega un parametro de proyecto (compartido) a una o varias categorias: 'name', 'type' (text, integer, "
            "number, length, yesno; def. text), 'categories' (ej. [\"Walls\", \"Muros\"]) y 'applies_to' (instance, "
            "def.; o type). Despues se rellena con set_parameter y sale en las tablas. No toca tu archivo de "
            "parametros compartidos (usa uno temporal propio)."
        ),
        "inputSchema": _obj(
            {
                "name": {"type": "string", "minLength": 1, "maxLength": 60},
                "type": {"type": "string", "enum": ["text", "integer", "number", "length", "yesno"]},
                "categories": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 20},
                "applies_to": {"type": "string", "enum": ["instance", "type"]},
            },
            ["name", "categories"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_links",
        "description": "Vinculos RVT del proyecto (nombre, estado, instancias). Solo lectura.",
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "link_revit_file",
        "description": (
            "Vincula un .rvt LOCAL (ruta absoluta) al proyecto activo, en el origen. El archivo vinculado solo se lee, "
            "no se modifica. Exige backup_project en proyectos ya existentes."
        ),
        "inputSchema": _obj({"path": {"type": "string", "minLength": 5, "description": "Ruta absoluta a un .rvt"}}, ["path"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "duplicate_view",
        "description": "Duplica una vista: 'mode' duplicate (def.), with_detailing o dependent; 'name' opcional (unico).",
        "inputSchema": _obj({"view_id": _ID, "mode": {"type": "string", "enum": ["duplicate", "with_detailing", "dependent"]}, "name": {"type": "string", "minLength": 1}}, ["view_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_view_templates",
        "description": "Plantillas de vista del proyecto (id, nombre, tipo). Solo lectura.",
        "inputSchema": _obj({"limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "apply_view_template",
        "description": "Aplica una plantilla de vista (list_view_templates) a una vista; se rechaza si el tipo no es compatible.",
        "inputSchema": _obj({"view_id": _ID, "template_id": _ID}, ["view_id", "template_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_mesh_shape",
        "description": (
            "Crea geometria LIBRE (DirectShape en Modelos genericos) a partir de caras planas: 'faces' = lista de caras, cada una "
            "de 3 a 12 vertices [x, y, z] en metros (max. 10000 caras por llamada; un 'solid' debe ir en una sola llamada). 'material' (nombre) "
            "o 'face_materials' (un nombre por cara). 'mode': mesh (def., superficie abierta) o solid (envolvente cerrada). "
            "Sirve para fachadas, placas, formas organicas, cubiertas inclinadas, etc."
        ),
        "inputSchema": _obj(
            {
                "name": {"type": "string", "minLength": 1, "maxLength": 80},
                "faces": {"type": "array", "items": {"type": "array", "items": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3}, "minItems": 3, "maxItems": 12}, "minItems": 1, "maxItems": 10000},
                "material": {"type": "string", "minLength": 1},
                "material_id": _ID,
                "face_materials": {"type": "array", "items": {"type": "string"}, "maxItems": 10000},
                "mode": {"type": "string", "enum": ["mesh", "solid"]},
            },
            ["name", "faces"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_elements_visibility",
        "description": "Oculta (visible=false, def.) o muestra (visible=true) elementos concretos en UNA vista (hasta 2000 ids); no cambia el modelo ni otras vistas. Util para despejar un corte (p. ej. ocultar la fachada de placas).",
        "inputSchema": _obj({"view_id": _ID, "element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 2000}, "visible": {"type": "boolean"}}, ["view_id", "element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_view_3d",
        "description": "Crea una vista 3D isometrica: 'name' (unico, def. '3D Claude'), 'direction' [x, y, z] hacia donde mira (def. [-1,-1,-0.7]) y 'style' opcional (shaded, consistent_colors, realistic...). Luego usa export_view_image para verla.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1}, "direction": {"type": "array", "items": {"type": "number"}, "minItems": 3, "maxItems": 3},
                             "style": {"type": "string", "enum": ["wireframe", "hidden_line", "shaded", "consistent_colors", "realistic"]}}),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_view_style",
        "description": "Cambia el estilo visual de una vista: wireframe, hidden_line, shaded, consistent_colors o realistic (para ver los colores de los materiales en 3D).",
        "inputSchema": _obj({"view_id": _ID, "style": {"type": "string", "enum": ["wireframe", "hidden_line", "shaded", "consistent_colors", "realistic"]}}, ["view_id", "style"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_materials",
        "description": "Materiales del proyecto (id, nombre, clase, color RGB, transparencia); 'query' filtra por nombre. Solo lectura.",
        "inputSchema": _obj({"query": {"type": "string", "minLength": 1}, "limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_material",
        "description": "Crea un material con 'name' unico y 'color' [r, g, b] (0-255); opcionales transparency (0-100), shininess (0-128), smoothness (0-100), material_class. Color visible en 3D y como relleno solido del color en los cortes. update:true modifica un material existente.",
        "inputSchema": _obj(
            {
                "name": {"type": "string", "minLength": 1, "maxLength": 80},
                "color": {"type": "array", "items": {"type": "integer", "minimum": 0, "maximum": 255}, "minItems": 3, "maxItems": 3},
                "transparency": {"type": "integer", "minimum": 0, "maximum": 100},
                "shininess": {"type": "integer", "minimum": 0, "maximum": 128},
                "smoothness": {"type": "integer", "minimum": 0, "maximum": 100},
                "material_class": {"type": "string", "minLength": 1},
                "update": {"type": "boolean"},
                "cut_pattern": {"type": "string", "minLength": 1, "description": "Patron (hatch) del corte, ver list_fill_patterns"},
                "surface_pattern": {"type": "string", "minLength": 1},
            },
            ["name", "color"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_type_with_material",
        "description": (
            "Crea un tipo de MURO o PISO de una sola capa con un material: 'category' (wall|floor, def. wall), 'name' unico, "
            "'material' (nombre) o 'material_id', 'thickness_mm' (def. 200), 'base_type' opcional (nombre a duplicar). "
            "Luego usa el nombre en create_wall / create_wall_loop ('wall_type') o create_floor ('floor_type')."
        ),
        "inputSchema": _obj(
            {
                "category": {"type": "string", "enum": ["wall", "floor"]},
                "name": {"type": "string", "minLength": 1, "maxLength": 80},
                "material": {"type": "string", "minLength": 1},
                "material_id": _ID,
                "thickness_mm": {"type": "number", "minimum": 1, "maximum": 5000},
                "base_type": {"type": "string", "minLength": 1},
            },
            ["name"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_schedule_fields",
        "description": "Nombres de los campos disponibles para una tabla de planificacion de una categoria (ej. Muros, Puertas, Habitaciones). Solo lectura.",
        "inputSchema": _obj({"category": {"type": "string", "minLength": 1}}, ["category"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_schedule",
        "description": (
            "Crea una tabla de planificacion de una categoria con los 'fields' indicados (nombres de list_schedule_fields), "
            "'sort_by' (uno de los campos), 'itemized' (def. true) y 'filters' [{field, op, value}] con op: equal, not_equal, "
            "contains, not_contains, begins_with, ends_with (valores de texto). Para plano: 'headings' y 'widths_mm' (uno por campo), "
            "'totals' (campos que se suman), 'text_mm' y 'show_title'. Leela con get_schedule_data; colocala en una "
            "lamina con place_view_on_sheet."
        ),
        "inputSchema": _obj(
            {
                "category": {"type": "string", "minLength": 1},
                "name": {"type": "string", "minLength": 1},
                "fields": {"type": "array", "items": {"type": "string", "minLength": 1}, "minItems": 1, "maxItems": 30},
                "sort_by": {"type": "string", "minLength": 1},
                "itemized": {"type": "boolean"},
                "filters": {"type": "array", "maxItems": 8, "items": {"type": "object"}},
                "headings": {"type": "array", "minItems": 1, "maxItems": 30, "items": {"type": "string", "maxLength": 80}},
                "widths_mm": {"type": "array", "minItems": 1, "maxItems": 30, "items": {"type": "number", "minimum": 3, "maximum": 400}},
                "totals": {"type": "array", "minItems": 1, "maxItems": 30, "items": {"type": "string", "minLength": 1}},
                "text_mm": {"type": "number", "minimum": 1, "maximum": 10}, "show_title": {"type": "boolean"},
                "metric_decimals": {"type": "integer", "minimum": 0, "maximum": 4, "description": "Muestra longitudes en m y areas en m2 con esos decimales, sin cambiar las unidades del proyecto"},
            },
            ["category", "fields"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "get_schedule_data",
        "description": "Lee el contenido de una tabla de planificacion (view_id de list_views): encabezado y filas de texto tal como se ven. Solo lectura.",
        "inputSchema": _obj({"view_id": _ID, "limit": _LIMIT}, ["view_id"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_elevation",
        "description": (
            "Crea alzados (1-4 vistas) desde un punto [x, y] en metros de una planta del nivel dado: 'count' (def. 4), "
            "'scale' (def. 50 = 1:50), 'name_prefix' opcional. Devuelve los ids de las vistas."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID, "point": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"},
                "count": {"type": "integer", "minimum": 1, "maximum": 4},
                "scale": {"type": "integer", "minimum": 1, "maximum": 5000},
                "name_prefix": {"type": "string", "minLength": 1},
            },
            ["level_id", "point"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_dimension",
        "description": (
            "Crea una cota en una vista de planta entre dos muros rectos PARALELOS o dos REJILLAS paralelas (element_a, element_b), entre sus caras "
            "mas cercanas (muros) o ejes (rejillas). 'offset_m' desplaza la linea de cota a lo largo del muro (def. 0.5). Devuelve el valor medido."
        ),
        "inputSchema": _obj({"view_id": _ID, "element_a": _ID, "element_b": _ID, "offset_m": {"type": "number", "minimum": -1000, "maximum": 1000}}, ["view_id", "element_a", "element_b"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_types",
        "description": (
            "Tipos (ElementType) de una categoria con id, nombre y familia: tipos de muro, de piso, de puerta, de "
            "aparato... Filtra con 'name_contains'. Para ver o cambiar parametros de TIPO usa el id con "
            "get_element_parameters / set_parameter (afecta a todas las instancias)."
        ),
        "inputSchema": _obj({"category": {"type": "string", "minLength": 1}, "name_contains": {"type": "string", "minLength": 1}, "limit": _LIMIT}, ["category"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "place_view_on_sheet",
        "description": (
            "Coloca una vista (planta, seccion, alzado, 3D) en una lamina. 'point_mm' = [x, y] en mm desde la esquina "
            "inferior izquierda de la lamina (def.: centro). 'rotation' gira la vista 90 grados en el papel; 'show_title' false oculta su titulo. Tambien coloca tablas y "
            "cuadros de tablero (ahi point_mm es su esquina superior izquierda). Se niega si la vista ya esta en una lamina."
        ),
        "inputSchema": _obj({"sheet_id": _ID, "view_id": _ID, "point_mm": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2},
                             "rotation": {"type": "string", "enum": ["none", "clockwise", "counterclockwise"]}, "show_title": {"type": "boolean"}}, ["sheet_id", "view_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_section",
        "description": (
            "Crea una vista de seccion vertical a lo largo de la linea 'start'->'end' ([x, y] en metros) sobre un "
            "nivel. Mira hacia la IZQUIERDA del sentido start->end. 'height_m' (def. 3.5), 'depth_m' de profundidad "
            "(def. 3), 'base_m' bajo/sobre el nivel (def. -0.3), 'name', 'scale' (1:20, 1:50...), 'detail_level' y 'style'. Para un corte por fachada/constructivo usa una linea corta, poca altura y escala grande. Luego puedes verla con export_view_image. (Cortes escalonados: la API de Revit no permite crearlos; se hacen en la interfaz con 'Dividir segmento'.)"
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID, "start": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"}, "end": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"},
                "height_m": {"type": "number", "minimum": 0.1, "maximum": 1000},
                "depth_m": {"type": "number", "minimum": 0.1, "maximum": 1000},
                "base_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                "name": {"type": "string", "minLength": 1},
                "scale": {"type": "integer", "minimum": 1, "maximum": 5000, "description": "Escala 1:scale (p. ej. 20, 50, 100)"},
                "detail_level": {"type": "string", "enum": ["coarse", "medium", "fine"]},
                "style": {"type": "string", "enum": ["wireframe", "hidden_line", "shaded", "consistent_colors", "realistic"]},
            },
            ["level_id", "start", "end"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "tag_elements",
        "description": (
            "Etiqueta elementos (hasta 100) en una vista con la etiqueta por defecto de su categoria; las habitaciones "
            "usan etiqueta de habitacion (en planta y en cortes). Opcionales: 'tag_type' (nombre del tipo, p. ej. 'Room Tag With Area'; "
            "ver list_types con RoomTags, DoorTags, WindowTags) y 'points' (donde va cada etiqueta, uno por elemento: [x, y] del modelo o [x, y, z] en cortes). "
            "Informa los que no se pudieron etiquetar (p. ej. falta la familia de etiqueta: cargala con load_family)."
        ),
        "inputSchema": _obj({"view_id": _ID, "element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 100}, "tag_type": {"type": "string", "minLength": 1, "maxLength": 200},
                             "points": {"type": "array", "minItems": 1, "maxItems": 100, "items": {"type": "array", "items": {"type": "number", "minimum": -10000, "maximum": 10000}, "minItems": 2, "maxItems": 3}}}, ["view_id", "element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "measure_distance",
        "description": (
            "Distancia entre dos elementos (solo lectura): separacion de cuadros envolventes (total, por eje y "
            "horizontal), distancia entre centros y, si ambos son lineales (muros, tuberias), la distancia entre ejes. "
            "Util para contrastar cotas de los planos."
        ),
        "inputSchema": _obj({"element_a": _ID, "element_b": _ID}, ["element_a", "element_b"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "export_quantities_csv",
        "description": (
            "Como get_quantities, pero guarda el resultado en un CSV (separador ';', UTF-8, abre bien en Excel). "
            "'path' absoluta local terminada en .csv (no sobrescribe); si se omite va a ~/.revit-mcp/exports."
        ),
        "inputSchema": _obj(
            {
                "category": {"type": "string", "minLength": 1},
                "group_by": {"type": "string", "enum": ["type", "level", "none"]},
                "type_name": {"type": "string", "minLength": 1},
                "path": {"type": "string", "minLength": 5, "description": "Ruta absoluta .csv"},
            },
            ["category"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_pipe_types",
        "description": (
            "Tipos de tuberia y de sistema de tuberia (sanitario, agua fria...) del proyecto, y los segmentos de material. "
            "Si no hay tipos, el proyecto se creo sin plantilla de plomeria (usa template ...Plumbing-Default_Metric.rte)."
        ),
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_connectors",
        "description": (
            "Conectores MEP de un elemento (aparato sanitario, tuberia, equipo): indice estable, dominio, posicion y "
            "direccion, diametro, si esta conectado y a que. El 'index' se usa en create_pipe y connect_pipes."
        ),
        "inputSchema": _obj({"element_id": _ID}, ["element_id"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_pipe",
        "description": (
            "Crea una tuberia. Modo puntos: 'start' y 'end' [x, y] en metros + 'start_elevation_m' sobre el nivel. "
            "Modo aparato: 'from_element_id' + 'from_connector_index' (list_connectors) parte del conector del aparato "
            "(queda conectada) y solo hace falta 'end'. Altura final: 'end_elevation_m' o 'slope_percent' (baja el "
            "extremo final, p. ej. 2 = 2% para desague). 'diameter_mm', 'pipe_type' y 'system_type' por nombre (def.: "
            "primer tipo y sistema sanitario; ver list_pipe_types). Funciona en batch_execute."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "start": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"},
                "end": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] m"},
                "start_elevation_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                "end_elevation_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                "slope_percent": {"type": "number", "minimum": 0, "maximum": 50},
                "diameter_mm": {"type": "number", "minimum": 5, "maximum": 2000},
                "pipe_type": {"type": "string", "minLength": 1},
                "system_type": {"type": "string", "minLength": 1},
                "from_element_id": _ID,
                "from_connector_index": {"type": "integer", "minimum": 0, "maximum": 100},
            },
            ["level_id", "end"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "connect_pipes",
        "description": (
            "Une dos elementos con conectores de tuberia (tuberia-tuberia o tuberia-aparato): 'a' y 'b' = "
            "{element_id, connector_index?}. Sin indice elige el par libre mas cercano. Conexion directa, union o codo "
            "segun la geometria. 'max_gap_m' (def. 1) limita la distancia."
        ),
        "inputSchema": _obj(
            {
                "a": {"type": "object", "description": "{element_id, connector_index?}"},
                "b": {"type": "object", "description": "{element_id, connector_index?}"},
                "max_gap_m": {"type": "number", "minimum": 0, "maximum": 100},
            },
            ["a", "b"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "get_quantities",
        "description": (
            "Cantidades de una categoria (solo lectura): cantidad, area m2, volumen m3 y longitud m, agrupadas por "
            "'type' (def.), 'level' o 'none'. Opcional 'type_name' filtra por parte del nombre del tipo. Ej.: Muros, "
            "Pisos, Tuberias (PipeCurves), Aparatos sanitarios."
        ),
        "inputSchema": _obj(
            {
                "category": {"type": "string", "minLength": 1},
                "group_by": {"type": "string", "enum": ["type", "level", "none"]},
                "type_name": {"type": "string", "minLength": 1},
            },
            ["category"],
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_wall_loop",
        "description": (
            "Crea muros siguiendo un poligono en una sola operacion (un solo deshacer): 'points' [[x, y], ...] en "
            "metros (3-100), cerrado por defecto ('closed': false = polilinea abierta). 'height_m' (def. 3) y "
            "'wall_type' opcionales. Devuelve 'wall_ids'. Funciona en batch_execute."
        ),
        "inputSchema": _obj(
            {
                "level_id": _ID,
                "points": {"type": "array", "minItems": 2, "maxItems": 100,
                           "items": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2}},
                "closed": {"type": "boolean"},
                "height_m": {"type": "number", "minimum": 0.01, "maximum": 1000},
                "wall_type": {"type": "string", "minLength": 1},
            },
            ["level_id", "points"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_families",
        "description": (
            "Familias cargadas en el proyecto con sus tipos (id, nombre), categoria y forma de colocacion "
            "(OneLevelBased = por nivel; OneLevelBasedHosted = en muro, p. ej. puertas/ventanas; WorkPlaneBased = sobre "
            "una cara de piso/muro, tipico de aparatos sanitarios). Filtra con 'category' (ej. PlumbingFixtures / "
            "Aparatos sanitarios, Furniture) y/o 'name_contains'. Los ids de tipo sirven para place_family_instance."
        ),
        "inputSchema": _obj(
            {
                "category": {"type": "string", "minLength": 1, "description": "Ej.: PlumbingFixtures, Furniture, Doors"},
                "name_contains": {"type": "string", "minLength": 1, "description": "Parte del nombre de la familia"},
                "limit": _LIMIT,
            }
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "load_family",
        "description": (
            "Carga en el proyecto una familia desde un archivo .rfa LOCAL (ruta absoluta, p. ej. D:\\\\Descargas\\\\wc.rfa). "
            "El .rfa no se modifica. Si la familia ya esta cargada no la sobrescribe y lo indica. Devuelve los tipos "
            "(ids) para usarlos con place_family_instance. En un proyecto ya existente exige backup_project antes."
        ),
        "inputSchema": _obj({"path": {"type": "string", "minLength": 5, "description": "Ruta absoluta a un .rfa"}}, ["path"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "place_family_instance",
        "description": (
            "Coloca una instancia de un tipo de familia. 'point' = [x, y] en metros; 'level_id' (list_levels); "
            "'elevation_m' sobre el nivel (def. 0); 'rotation_deg'. Segun la familia: por nivel (basta point); en muro "
            "(puertas/ventanas: 'host_id' = muro, point sobre el muro); sobre cara (aparatos sanitarios: 'host_id' = piso "
            "-> cara superior, o muro -> cara mas cercana). Devuelve id, ubicacion, anfitrion y conectores."
        ),
        "inputSchema": _obj(
            {
                "type_id": _ID,
                "level_id": _ID,
                "point": {"type": "array", "items": {"type": "number"}, "minItems": 2, "maxItems": 2, "description": "[x, y] en metros"},
                "elevation_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                "rotation_deg": {"type": "number", "minimum": -3600, "maximum": 3600},
                "host_id": _ID,
            },
            ["type_id", "level_id", "point"],
        ),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "get_warnings",
        "description": (
            "Advertencias de Revit agrupadas por tipo, de mas a menos frecuentes (descripcion, cantidad, gravedad, "
            "ids de ejemplo). Solo lectura. Punto de partida de una revision."
        ),
        "inputSchema": _obj({"limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "review_model",
        "description": (
            "Revision automatica de calidad del modelo (solo lectura) con hallazgos ordenados por gravedad, cada uno "
            "con SUGERENCIA y ids de ejemplo: advertencias, habitaciones sin colocar/no cerradas/numeros repetidos, "
            "elementos duplicados, muros muy cortos, niveles sin planta o repetidos, laminas vacias y vistas fuera de "
            "laminas, aparatos con conectores sin conectar, familias in situ. Si una comprobacion falla, las demas "
            "siguen (campo check_errors). Despues profundiza con inspect_element, check_clashes y get_warnings."
        ),
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "check_clashes",
        "description": (
            "Colisiones (interferencias) entre dos categorias, con la geometria real: devuelve pares de elementos y "
            "el volumen de cruce en m3 (ignora los que solo se tocan: 'min_volume_m3', def. 0.0001). Categorias en "
            "ingles o espanol (Walls/Muros, Pipes -> PipeCurves/Tuberias, Floors/Pisos, StructuralColumns, "
            "PlumbingFixtures/Aparatos sanitarios...). Puede ser la misma categoria en ambos lados. 'level_id' acota. "
            "Los elementos que Revit tiene unidos entre si (p. ej. muros que se cruzan o llegan en T) NO se reportan: la union es intencional. "
            "Maximo 400 elementos en category_a; se corta a los 20 s (partial=true). Solo lectura."
        ),
        "inputSchema": _obj(
            {
                "category_a": {"type": "string", "minLength": 1, "description": "Ej.: Muros, PipeCurves"},
                "category_b": {"type": "string", "minLength": 1, "description": "Ej.: Floors, StructuralFraming"},
                "level_id": _ID,
                "min_volume_m3": {"type": "number", "minimum": 0, "maximum": 1000, "description": "Volumen minimo de cruce (m3)"},
                "limit": {"type": "integer", "minimum": 1, "maximum": 100, "description": "Maximo de pares devueltos (def. 50)"},
            },
            ["category_a", "category_b"],
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "inspect_element",
        "description": (
            "Inspeccion a fondo de un elemento (solo lectura): tipo, nivel, ubicacion y tamano en metros, anfitrion, "
            "familia, area (habitaciones), conectores abiertos, parametros de texto vacios y una lista 'issues' con "
            "problemas probables (tamano absurdo, familia in situ, sin anfitrion, conectores sin conectar...)."
        ),
        "inputSchema": _obj({"element_id": _ID}, ["element_id"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "compare_expected",
        "description": (
            "Contrasta el modelo con valores esperados sacados de los planos (solo lectura). 'rooms': lista de "
            "{number o name, area_m2, tolerance_pct (def. 3)}; 'counts': lista de {category, type_name (opcional, "
            "coincidencia parcial), count}. Devuelve ok/diff/missing por fila, las habitaciones del modelo que no "
            "estan en lo esperado y un resumen. Lee las cifras del plano del usuario (imagen/PDF) y pasalas aqui."
        ),
        "inputSchema": _obj(
            {
                "rooms": {"type": "array", "maxItems": 200, "items": {"type": "object"}, "description": "[{number|name, area_m2, tolerance_pct}]"},
                "counts": {"type": "array", "maxItems": 50, "items": {"type": "object"}, "description": "[{category, type_name?, count}]"},
            }
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "export_view_image",
        "description": (
            "Exporta una vista (planta, seccion, alzado, 3D o lamina; def.: la activa) como imagen PNG y te la "
            "MUESTRA para que la veas y la compares con los planos o fotos del usuario. 'pixel_size' 400-3000 "
            "(def. 1600). Encuadre: 'fit' = 'model' (def.: recorta al modelo visible; en 3D usa caja de seccion y "
            "oculta niveles/rejillas) o 'view' (toda la extension de la vista); 'focus_ids' encuadra solo esos "
            "elementos (p. ej. un mueble y su cuarto); 'margin_m' margen (def. 0.4). 'save_to' (ruta .png absoluta "
            "que no exista) guarda una copia para el usuario. Solo lectura: el encuadre es temporal y se revierte."
        ),
        "inputSchema": _obj(
            {
                "view_id": _ID,
                "pixel_size": {"type": "integer", "minimum": 400, "maximum": 3000, "description": "Ancho en pixeles (def. 1600)"},
                "fit": {"type": "string", "enum": ["model", "view"]},
                "focus_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 500},
                "margin_m": {"type": "number", "minimum": 0, "maximum": 50},
                "save_to": {"type": "string", "minLength": 5, "maxLength": 520},
            }
        ),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "backup_project",
        "description": (
            "Copia de seguridad del archivo .rvt guardado en disco del proyecto (copia el archivo; no cambia el "
            "proyecto abierto ni la lista de Recientes). Por defecto va a <carpeta del proyecto>\\_mcp_backups con "
            "fecha y hora; 'folder' (ruta absoluta local) permite otra carpeta. Nunca sobrescribe. Avisa si el "
            "proyecto tiene cambios sin guardar (no estan en la copia). OBLIGATORIO antes de modificar un proyecto "
            "que ya existe en disco: las tools de escritura se niegan hasta que se haga."
        ),
        "inputSchema": _obj({"folder": {"type": "string", "minLength": 3, "description": "Carpeta destino absoluta (opcional)"}}),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "undo_last_action",
        "description": (
            "Deshace la ULTIMA accion de escritura hecha por este MCP (create_*, set_parameter, delete_elements o "
            "batch_execute completo) en el documento activo. Se niega si lo ultimo que cambio el modelo fue una "
            "accion del usuario (para no deshacer su trabajo) o si ya se deshizo. Un solo paso por llamada."
        ),
        "inputSchema": _obj(),
        "annotations": {"readOnlyHint": False, "destructiveHint": True, "idempotentHint": False},
    },
    {
        "name": "open_project",
        "description": (
            "Abre un proyecto .rvt o una familia .rfa existente y lo activa en Revit (si ya esta abierto, solo lo activa). "
            "Con un .rfa puedes seguir editando una familia guardada (add_family_*, save_family). "
            "'path' debe ser una ruta local absoluta. Funciona tambien desde la pantalla de inicio."
        ),
        "inputSchema": _obj({"path": {"type": "string", "minLength": 3, "description": "Ruta absoluta a un .rvt o .rfa"}}, ["path"]),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True},
    },
    {
        "name": "create_project",
        "description": (
            "Crea un proyecto nuevo desde la plantilla por defecto de Revit (o 'template', un .rte), lo guarda en "
            "'path' (.rvt, ruta absoluta; NO sobrescribe archivos existentes) y lo activa. Usalo para empezar "
            "un modelo sin tocar la interfaz."
        ),
        "inputSchema": _obj(
            {
                "path": {"type": "string", "minLength": 3, "description": "Ruta absoluta donde guardar el nuevo .rvt"},
                "template": {"type": "string", "minLength": 3, "description": "Ruta absoluta a una plantilla .rte (opcional)"},
            },
            ["path"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
    {
        "name": "save_project",
        "description": (
            "GUARDA el proyecto (o familia) en su propio archivo, sin cerrarlo (equivale a Ctrl+S). Solo para "
            "documentos que ya tienen archivo y no son compartidos; si el archivo ya existia exige backup_project "
            "antes. Usala al terminar cambios que el usuario pidio conservar."
        ),
        "inputSchema": _obj({}, []),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True},
    },
    {
        "name": "close_project",
        "description": (
            "CIERRA un proyecto abierto. Exige confirm=true y 'save' explicito: save=true guarda antes de cerrar "
            "(solo si ya tiene archivo); save=false DESCARTA los cambios sin guardar y no se puede deshacer. "
            "Confirma con el usuario antes de usarla."
        ),
        "inputSchema": _obj(
            {
                "confirm": {"type": "boolean", "description": "Debe ser true"},
                "save": {"type": "boolean", "description": "true = guardar; false = descartar cambios"},
            },
            ["confirm", "save"],
        ),
        "annotations": {"readOnlyHint": False, "destructiveHint": True, "idempotentHint": False},
    },
]
TOOLS += [
    {
        "name": "create_layered_type",
        "description": "Crea un tipo de MURO o PISO con VARIAS capas (para cortes constructivos): 'layers' = lista de {material, thickness_mm, function}. Orden: de fuera hacia dentro (muro) o de arriba hacia abajo (piso). function: structure (nucleo, al menos una), substrate, insulation, finish1, finish2, membrane. Cada capa se dibuja con su material en los cortes. Luego usalo en create_wall / create_floor.",
        "inputSchema": _obj({"category": {"type": "string", "enum": ["wall", "floor"]}, "name": {"type": "string", "minLength": 1, "maxLength": 80},
                             "base_type": {"type": "string", "minLength": 1},
                             "layers": {"type": "array", "minItems": 1, "maxItems": 12, "items": {"type": "object", "properties": {
                                 "material": {"type": "string", "minLength": 1}, "thickness_mm": {"type": "number", "minimum": 0, "maximum": 5000},
                                 "function": {"type": "string", "enum": ["structure", "substrate", "insulation", "finish1", "finish2", "membrane"]}},
                                 "required": ["material"], "additionalProperties": False}}}, ["name", "layers"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_fill_patterns",
        "description": "Lista los patrones de relleno (hatch) del proyecto: nombre, target (Drafting/Model) y si es solido. Sirven para 'cut_pattern' y 'surface_pattern' de create_material.",
        "inputSchema": _obj({"query": {"type": "string", "minLength": 1}, "limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_text_note",
        "description": "Crea una nota de texto en una vista. 'point' [x, y] en metros: en plantas son coordenadas del modelo; en cortes/alzados, medidas desde el origen de la vista (x a la derecha, y hacia arriba). Util para rotular capas y niveles en cortes. Opcionales: 'size_mm' (altura del texto en papel), 'bold', 'align', 'rotation_deg' y 'width_mm' (ancho en papel; parte el texto en renglones).",
        "inputSchema": _obj({"view_id": _ID, "point": _POINT, "text": {"type": "string", "minLength": 1, "maxLength": 2000}, "size_mm": {"type": "number", "minimum": 0.5, "maximum": 50}, "bold": {"type": "boolean"},
                             "align": {"type": "string", "enum": ["left", "center", "right"]}, "rotation_deg": {"type": "number", "minimum": -360, "maximum": 360}, "width_mm": {"type": "number", "minimum": 1, "maximum": 1000}}, ["view_id", "point", "text"]),
        "annotations": {"destructiveHint": False},
    },
]
TOOLS += [
    {
        "name": "export_document",
        "description": "Exporta a PDF, DWG o IFC y devuelve la ruta de los archivos (carpeta ~/.revit-mcp/exports/documentos). PDF/DWG: 'view_ids' (laminas o vistas; sin ellas: todas las laminas, max 100); 'combine' (PDF, def. true = un solo archivo). IFC exporta el modelo completo. 'name' opcional.",
        "inputSchema": _obj({"format": {"type": "string", "enum": ["pdf", "dwg", "ifc"]}, "view_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 100},
                             "combine": {"type": "boolean"}, "name": {"type": "string", "minLength": 1, "maxLength": 80}}, ["format"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "layout_sheet",
        "description": "Coloca varias vistas (plantas, cortes, 3D) en una lamina, repartidas en una cuadricula ('columns' def. automatico, 'margin_mm' def. 20). Una vista solo puede estar en una lamina. Si no caben, reduce su escala.",
        "inputSchema": _obj({"sheet_id": _ID, "view_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 24}, "columns": {"type": "integer", "minimum": 1, "maximum": 6},
                             "margin_mm": {"type": "number", "minimum": 0, "maximum": 200}}, ["sheet_id", "view_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "move_elements",
        "description": "Mueve elementos (hasta 500) sumando un desplazamiento en metros: dx_m, dy_m, dz_m. Un solo paso de deshacer.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 500}, "dx_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                             "dy_m": {"type": "number", "minimum": -1000, "maximum": 1000}, "dz_m": {"type": "number", "minimum": -1000, "maximum": 1000}}, ["element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "copy_elements",
        "description": "Copia elementos (hasta 200) desplazando la copia dx_m, dy_m, dz_m metros. Devuelve los ids nuevos.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 200}, "dx_m": {"type": "number", "minimum": -1000, "maximum": 1000},
                             "dy_m": {"type": "number", "minimum": -1000, "maximum": 1000}, "dz_m": {"type": "number", "minimum": -1000, "maximum": 1000}}, ["element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "rotate_elements",
        "description": "Gira elementos (hasta 500) 'angle_deg' grados (positivo = antihorario) alrededor de un eje vertical que pasa por 'center' [x, y] en metros.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 500}, "center": _POINT, "angle_deg": {"type": "number", "minimum": -360, "maximum": 360}}, ["element_ids", "center", "angle_deg"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_column",
        "description": "Coloca una columna en 'point' [x, y] sobre un nivel. Usa 'type_id' (list_families/list_types) o la primera familia de columna cargada; 'top_level_id' opcional. Si el proyecto no tiene familias de columna, carga una con load_family.",
        "inputSchema": _obj({"level_id": _ID, "point": _POINT, "type_id": _ID, "top_level_id": _ID}, ["level_id", "point"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_roof",
        "description": "Crea una cubierta por huella: 'boundary' = lista de puntos [x, y] (metros, 3 a 200), 'level_id', 'roof_type' (nombre, opcional), 'slope_percent' (0 = plana) y 'offset_m' sobre el nivel. 'sloped_edges' = indices de los lados con pendiente (el lado i va del punto i al i+1): sin ella todos se inclinan (cuatro aguas); con dos lados opuestos queda a dos aguas.",
        "inputSchema": _obj({"level_id": _ID, "boundary": {"type": "array", "minItems": 3, "maxItems": 200, "items": _POINT}, "roof_type": {"type": "string", "minLength": 1},
                             "slope_percent": {"type": "number", "minimum": 0, "maximum": 300}, "offset_m": {"type": "number", "minimum": -100, "maximum": 100},
                             "sloped_edges": {"type": "array", "minItems": 1, "maxItems": 200, "uniqueItems": True, "items": {"type": "integer", "minimum": 0, "maximum": 199}}}, ["level_id", "boundary"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_stairs",
        "description": "Crea una escalera recta entre dos niveles: 'start' y 'end' [x, y] en metros (linea central del tramo), 'width_m' (def. 1.2). Revit calcula contrahuellas y huellas; la respuesta las informa (si no cumplen el codigo, alarga el tramo).",
        "inputSchema": _obj({"base_level_id": _ID, "top_level_id": _ID, "start": _POINT, "end": _POINT, "width_m": {"type": "number", "minimum": 0.5, "maximum": 6}, "stairs_type": {"type": "string", "minLength": 1, "maxLength": 120, "description": "Tipo de escalera (list_types con Stairs); def.: el del proyecto"}}, ["base_level_id", "top_level_id", "start", "end"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "import_cad",
        "description": "Importa un .dwg (ruta absoluta local) en una planta o vista de dibujo ('view_id') como base para trazar. 'unit': meter (def.), millimeter, centimeter, foot, inch. Se coloca en el origen.",
        "inputSchema": _obj({"path": {"type": "string", "minLength": 3}, "view_id": _ID, "unit": {"type": "string", "enum": ["meter", "millimeter", "centimeter", "foot", "inch"]}}, ["path", "view_id"]),
        "annotations": {"destructiveHint": False},
    },
]
TOOLS += [
    {
        "name": "verify_elements",
        "description": "Verifica elementos recien creados o editados (hasta 500 ids): que existan, tengan geometria y tamano razonable (muros con largo y volumen, pisos con area, habitaciones cerradas, instancias ubicadas) y que no tengan advertencias de Revit. Devuelve ok por elemento y los problemas. Usala despues de crear para no entregar resultados rotos.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 500}}, ["element_ids"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "snapshot_model",
        "description": "Guarda una 'foto' del modelo (elementos principales con tipo, ubicacion y area) con un nombre, en ~/.revit-mcp/snapshots. Sirve para comparar despues con compare_snapshots.",
        "inputSchema": _obj({"name": {"type": "string", "pattern": "^[A-Za-z0-9_\\-]{1,40}$", "minLength": 1, "maxLength": 40}}, ["name"]),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": True},
    },
    {
        "name": "compare_snapshots",
        "description": "Compara el snapshot 'a' con el snapshot 'b' o, si no das 'b', con el modelo ACTUAL: lista elementos agregados, eliminados y modificados (tipo, nombre, posicion o area).",
        "inputSchema": _obj({"a": {"type": "string", "minLength": 1, "maxLength": 40}, "b": {"type": "string", "minLength": 1, "maxLength": 40}, "limit": _LIMIT}, ["a"]),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "list_profiles",
        "description": "Lista los perfiles de proyecto (plantillas de arranque: niveles, materiales, tipos con capas) disponibles en la carpeta profiles/ del repositorio (o REVIT_MCP_PROFILES).",
        "inputSchema": _obj({}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "apply_profile",
        "description": "Aplica un perfil de proyecto al documento activo: ejecuta en orden sus pasos de creacion (niveles, materiales, tipos...). Se detiene en el primer error salvo continue_on_error. Con dry_run=true solo valida y muestra el plan, sin tocar el modelo.",
        "inputSchema": _obj({"profile": {"type": "string", "pattern": "^[A-Za-z0-9_\\-]{1,40}$", "minLength": 1, "maxLength": 40}, "dry_run": {"type": "boolean"}, "continue_on_error": {"type": "boolean"}}, ["profile"]),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },
]
DRY_RUN_TOOLS = ("set_level_extents", "create_room_separation", "create_dimension_chain", "create_spot_elevation", "join_elements", "replace_text", "create_pipe_network", "configure_pipe_system", "set_elements_graphics", "configure_view", "setup_panel", "create_circuit", "create_panel_schedule", "create_drafting_view", "draw_detail_lines", "create_curtain_wall", "create_stairs_path", "modify_wall", "change_element_type", "mirror_elements", "create_ceiling", "create_wall_opening", "create_floor_opening", "create_railing", "create_stairs_railing", "flip_element", "create_level", "create_wall", "create_floor", "create_room", "create_sheet", "set_parameter", "delete_elements", "load_family", "place_family_instance",
                 "create_pipe", "connect_pipes", "create_wall_loop", "place_view_on_sheet", "create_section", "tag_elements", "create_schedule", "create_elevation", "create_dimension",
                 "route_pipe", "connect_branch", "create_grid", "add_project_parameter", "link_revit_file", "duplicate_view", "apply_view_template", "create_material",
                 "create_type_with_material", "create_layered_type", "create_text_note", "layout_sheet", "move_elements", "copy_elements", "rotate_elements", "create_column",
                 "create_roof", "create_stairs", "import_cad", "add_family_box", "add_family_block", "add_family_sweep", "add_family_blend", "set_family_formula", "set_family_type", "add_family_extrusion", "add_family_revolve", "add_family_parameter", "add_family_type", "set_view_style", "create_view_3d", "create_mesh_shape", "set_elements_visibility")
_FAM_MATERIAL = {"type": "object", "properties": {"name": {"type": "string", "minLength": 1, "maxLength": 60}, "color": {"type": "array", "minItems": 3, "maxItems": 3, "items": {"type": "integer", "minimum": 0, "maximum": 255}}}, "required": ["name"], "additionalProperties": False, "description": "{name, color:[r,g,b]}: crea el material en la familia si no existe."}
_FAM_PROFILE = {"type": "object", "properties": {"shape": {"type": "string", "enum": ["rectangle", "circle", "polygon"]}, "width_m": {"type": "number", "minimum": 0.004, "maximum": 1000}, "depth_m": {"type": "number", "minimum": 0.004, "maximum": 1000},
                "radius_m": {"type": "number", "minimum": 0.004, "maximum": 500}, "points": {"type": "array", "minItems": 3, "maxItems": 200, "items": _POINT}, "center": _POINT,
                "fillet_m": {"type": "number", "minimum": 0, "maximum": 50, "description": "Radio para redondear todas las esquinas (rectangle/polygon) con arcos tangentes"}},
                "required": ["shape"], "additionalProperties": False}
TOOLS += [

    {
        "name": "list_family_templates",
        "description": "Lista las plantillas de familia (.rft) que trae Revit (modelo generico, mobiliario, puerta, ventana...). 'query' filtra por nombre. Usa el nombre como 'template' en create_family.",
        "inputSchema": _obj({"query": {"type": "string", "minLength": 1}, "limit": {"type": "integer", "minimum": 1, "maximum": 200}}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_family",
        "description": "Crea un archivo de familia nuevo (.rfa, ruta absoluta que no exista) desde una plantilla ('template': nombre de list_family_templates o ruta .rft) y lo deja abierto y activo para editarlo. Siguientes pasos: add_family_box / add_family_extrusion / add_family_revolve, add_family_parameter, add_family_type y save_family.",
        "inputSchema": _obj({"path": {"type": "string", "minLength": 1}, "template": {"type": "string", "minLength": 1}}, ["path", "template"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_box",
        "description": "Agrega a la familia activa una caja PARAMETRICA centrada: crea los parametros de tipo 'Ancho', 'Fondo' y 'Altura' (renombrables con width_param/depth_param/height_param) amarrados a la geometria, de modo que al cambiar el parametro la caja cambia de tamano. 'material' opcional {name, color:[r,g,b]} crea un parametro 'Material'. Medidas iniciales en metros.",
        "inputSchema": _obj({"width_m": {"type": "number", "minimum": 0.01, "maximum": 200}, "depth_m": {"type": "number", "minimum": 0.01, "maximum": 200}, "height_m": {"type": "number", "minimum": 0.01, "maximum": 200},
                             "width_param": {"type": "string", "minLength": 1, "maxLength": 60}, "depth_param": {"type": "string", "minLength": 1, "maxLength": 60}, "height_param": {"type": "string", "minLength": 1, "maxLength": 60},
                             "material": _FAM_MATERIAL}),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_extrusion",
        "description": (
            "Agrega a la familia activa una extrusion (solida o vacio 'solid': false) desde 'profile': {shape: rectangle "
            "(width_m, depth_m) | circle (radius_m) | polygon (points [[u,v],...])}, 'center' [u, v] opcional y 'fillet_m' "
            "(redondea todas las esquinas con arcos reales: cantos suaves de tapiceria, cubiertas, jaladeras). 'plane': "
            "plan (def.; perfil [x, y] extruido hacia arriba desde base_m = cota z), front (perfil [x, z] dibujado en alzado "
            "frontal y extruido hacia +y desde base_m = cota y) o side (perfil [y, z] en alzado lateral, extruido hacia +x "
            "desde base_m = cota x). 'height_m' = largo de la extrusion. Usa front/side para siluetas que se ven de frente o "
            "de lado: brazos curvos de sillon, cojines con corona, patas en arco, molduras. No es parametrica. 'material' opcional."
        ),
        "inputSchema": _obj({"profile": _FAM_PROFILE, "height_m": {"type": "number", "minimum": 0.004, "maximum": 500}, "base_m": {"type": "number", "minimum": -500, "maximum": 500},
                             "plane": {"type": "string", "enum": ["plan", "front", "side"]},
                             "solid": {"type": "boolean"}, "material": _FAM_MATERIAL}, ["profile", "height_m"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_revolve",
        "description": "Agrega a la familia activa una revolucion alrededor del eje vertical: 'points' = perfil cerrado de [radio, altura] en metros (radio >= 0, 3 a 200 puntos), 'angle_deg' (def. 360). Sirve para columnas torneadas, copas, cupulas, conos. 'solid': false = vacio. 'material' opcional.",
        "inputSchema": _obj({"points": {"type": "array", "minItems": 3, "maxItems": 200, "items": _POINT}, "angle_deg": {"type": "number", "minimum": 1, "maximum": 360}, "solid": {"type": "boolean"}, "material": _FAM_MATERIAL}, ["points"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_parameter",
        "description": "Agrega un parametro a la familia activa: 'name', 'formula' opcional (en lugar de 'value'; p. ej. 'Largo / 2 - 50 mm'), 'type' (length, angle, number, integer, text, yesno, material; def. length), 'instance' (true = por instancia, def. de tipo), 'group' (geometry, materials, data, identity) y 'value' inicial (longitud en metros, angulo en grados).",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 60}, "type": {"type": "string", "enum": ["length", "angle", "number", "integer", "text", "yesno", "material"]},
                             "instance": {"type": "boolean"}, "group": {"type": "string", "enum": ["geometry", "materials", "data", "identity"]}, "value": {},
                             "formula": {"type": "string", "minLength": 1, "maxLength": 300}}, ["name"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_type",
        "description": "Crea un tipo nuevo (variante de tamano) en la familia activa con 'name' y 'values': {parametro: valor} (longitud en metros, angulo en grados, texto, true/false, nombre de material). Los parametros no indicados heredan del tipo actual.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 60}, "values": {"type": "object"}, "rename_current": {"type": "boolean", "description": "Renombra el tipo actual (p. ej. el tipo sin nombre de la plantilla) en vez de crear uno nuevo"}}, ["name"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "get_family_info",
        "description": "Describe la familia activa: categoria, tipos, parametros (valor del tipo actual, formula) y formas de geometria. Sirve para verificar lo construido.",
        "inputSchema": _obj({}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "save_family",
        "description": "Guarda la familia activa en su .rfa. Con 'load_into' (titulo o ruta de un proyecto abierto) la carga ademas en ese proyecto (exige copia de seguridad si el proyecto existe en disco); 'overwrite': true actualiza una familia ya cargada con el mismo nombre. Despues usa list_families / place_family_instance en el proyecto (pasa 'document').",
        "inputSchema": _obj({"load_into": {"type": "string", "minLength": 1}, "overwrite": {"type": "boolean"}}),
        "annotations": {"destructiveHint": False},
    },

]
_DIMVAL = {"type": ["number", "string"],
           "description": "Numero (metros) o nombre de un parametro de longitud de la familia; '-Nombre' en center = lado negativo."}
TOOLS += [

    {
        "name": "add_family_block",
        "description": "Agrega a la familia activa una CAJA ('shape': box, size {x,y,z}) o un CILINDRO ('shape': cylinder, size {diameter,z}) cuyo tamano, posicion del centro ('center' {x,y}) y cota inferior ('base') pueden ser un numero (metros) o el NOMBRE de un parametro de longitud, de modo que cambian al cambiar el tipo. En 'center', '-Nombre' coloca el centro del lado negativo del parametro (p. ej. patas de una mesa con x='PataX' y x='-PataX'). 'solid': false = vacio (agujeros). 'material' opcional. Los parametros pueden tener formula (add_family_parameter / set_family_formula). Requiere que la familia ya tenga algun parametro o tipo.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 40},
                             "shape": {"type": "string", "enum": ["box", "cylinder"]},
                             "size": {"type": "object", "properties": {"x": _DIMVAL, "y": _DIMVAL, "z": _DIMVAL, "diameter": _DIMVAL}, "additionalProperties": False},
                             "center": {"type": "object", "properties": {"x": _DIMVAL, "y": _DIMVAL}, "additionalProperties": False},
                             "base": _DIMVAL, "solid": {"type": "boolean"}, "material": _FAM_MATERIAL}, ["size"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_sweep",
        "description": "Agrega un BARRIDO a la familia activa: un perfil ('profile': rectangle {width_m, height_m} o circle {radius_m}) que recorre 'path' (lista de 2 a 50 puntos [x, y] en metros, tramos rectos) a la cota 'base_m'. Sirve para barandales, rodapies, tuberias, marcos. 'solid': false = vacio. 'material' opcional. No es parametrico.",
        "inputSchema": _obj({"path": {"type": "array", "minItems": 2, "maxItems": 50, "items": _POINT}, "base_m": {"type": "number", "minimum": -500, "maximum": 500},
                             "profile": {"type": "object", "properties": {"shape": {"type": "string", "enum": ["rectangle", "circle"]}, "width_m": {"type": "number", "minimum": 0.003, "maximum": 100},
                                                                         "height_m": {"type": "number", "minimum": 0.003, "maximum": 100}, "radius_m": {"type": "number", "minimum": 0.0015, "maximum": 50}},
                                         "required": ["shape"], "additionalProperties": False},
                             "solid": {"type": "boolean"}, "material": _FAM_MATERIAL}, ["path", "profile"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "add_family_blend",
        "description": "Agrega una FUSION (transicion entre dos perfiles de distinto tamano, p. ej. un pedestal que se afina): 'bottom' y 'top' son perfiles {shape: rectangle|circle|polygon, ...} de la MISMA forma, 'height_m' y 'base_m' (cota inferior). 'solid': false = vacio. 'material' opcional. No es parametrica.",
        "inputSchema": _obj({"bottom": _FAM_PROFILE, "top": _FAM_PROFILE, "height_m": {"type": "number", "minimum": 0.003, "maximum": 1000}, "base_m": {"type": "number", "minimum": -500, "maximum": 500},
                             "solid": {"type": "boolean"}, "material": _FAM_MATERIAL}, ["bottom", "top", "height_m"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_family_formula",
        "description": "Pone o cambia la FORMULA de un parametro de la familia activa ('parameter', 'formula'), p. ej. 'Largo / 2 - Retranqueo'. Usa + - * / ( ), nombres de parametro y numeros enteros (decimales como 1/2; unidades como '40 mm'). 'formula' vacia la quita. Se rechazan formulas con parametros inexistentes o circulares.",
        "inputSchema": _obj({"parameter": {"type": "string", "minLength": 1, "maxLength": 60}, "formula": {"type": "string", "maxLength": 300}}, ["parameter", "formula"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_family_type",
        "description": "Hace actual un tipo de la familia activa ('name'). Util para comprobar con get_family_info como cambia la geometria en cada tipo.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 60}}, ["name"]),
        "annotations": {"destructiveHint": False},
    },

]
TOOLS += [

    {
        "name": "modify_wall",
        "description": "Edita un muro recto existente: mueve su inicio y/o fin ('start', 'end' [x, y] en metros; omite el que no cambie), cambia 'height_m' (altura desconectada), 'base_offset_m' (desfase de base) o invierte su orientacion con flip=true. Los elementos alojados (puertas, ventanas) y las uniones con otros muros se ajustan solos.",
        "inputSchema": _obj({"wall_id": _ID, "start": _POINT, "end": _POINT, "height_m": {"type": "number", "minimum": 0.01, "maximum": 1000},
                             "base_offset_m": {"type": "number", "minimum": -1000, "maximum": 1000}, "flip": {"type": "boolean"}}, ["wall_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "change_element_type",
        "description": "Cambia el tipo de uno o varios elementos (hasta 200) de la misma categoria: muros, pisos, puertas, ventanas, cubiertas... Indica 'type_name' (nombre exacto del tipo; con 'family' si el mismo nombre existe en varias familias) o 'type_id'. Revit rechaza tipos de otra categoria.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 200}, "type_name": {"type": "string", "minLength": 1, "maxLength": 120},
                             "family": {"type": "string", "minLength": 1, "maxLength": 120}, "type_id": _ID}, ["element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "mirror_elements",
        "description": "Refleja elementos (hasta 200) respecto a un eje vertical que pasa por 'axis_start' y 'axis_end' ([x, y] en metros). Por defecto deja el original y crea la copia reflejada ('copy': false mueve el original). Devuelve los ids nuevos.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 200}, "axis_start": _POINT, "axis_end": _POINT, "copy": {"type": "boolean"}}, ["element_ids", "axis_start", "axis_end"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_ceiling",
        "description": "Crea un cielo raso (plafon) sobre un nivel: 'boundary' = puntos [x, y] en metros (3 a 200), 'offset_m' = altura sobre el nivel (def. 2.5), 'ceiling_type' (nombre, opcional). Informa el area.",
        "inputSchema": _obj({"level_id": _ID, "boundary": {"type": "array", "minItems": 3, "maxItems": 200, "items": _POINT}, "offset_m": {"type": "number", "minimum": 0, "maximum": 100},
                             "ceiling_type": {"type": "string", "minLength": 1, "maxLength": 120}}, ["level_id", "boundary"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_wall_opening",
        "description": "Corta un vano rectangular (sin puerta ni ventana) en un muro recto: 'center' [x, y] sobre el muro en metros, 'width_m', 'height_m' y 'sill_m' (antepecho, def. 0). Valida que quepa en el muro.",
        "inputSchema": _obj({"wall_id": _ID, "center": _POINT, "width_m": {"type": "number", "minimum": 0.05, "maximum": 100}, "height_m": {"type": "number", "minimum": 0.05, "maximum": 100},
                             "sill_m": {"type": "number", "minimum": 0, "maximum": 100}}, ["wall_id", "center", "width_m", "height_m"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_floor_opening",
        "description": "Corta un hueco en un piso, cubierta o cielo raso existente ('host_id'): 'boundary' = puntos [x, y] en metros (3 a 200). Util para el hueco de la escalera. Para huecos al crear el piso usa 'holes' en create_floor.",
        "inputSchema": _obj({"host_id": _ID, "boundary": {"type": "array", "minItems": 3, "maxItems": 200, "items": _POINT}}, ["host_id", "boundary"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_railing",
        "description": "Crea un barandal independiente siguiendo una trayectoria 'path' de 2 a 100 puntos [x, y] en metros, sobre un nivel. 'railing_type' (nombre, opcional).",
        "inputSchema": _obj({"level_id": _ID, "path": {"type": "array", "minItems": 2, "maxItems": 100, "items": _POINT}, "railing_type": {"type": "string", "minLength": 1, "maxLength": 120}}, ["level_id", "path"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_stairs_railing",
        "description": "Pone o rehace el barandal inclinado de una escalera ya creada (create_stairs o create_stairs_path). Revit ya le pone dos al crearla (vienen en 'railings'): con replace=true los cambia por los pedidos. 'side' both (def.), left o right, visto SUBIENDO; usa un solo lado si el otro va contra un muro. 'railing_type' opcional (list_types con StairsRailing). El descanso o la losa de llegada llevan aparte su create_railing.",
        "inputSchema": _obj({"stairs_id": _ID, "side": {"type": "string", "enum": ["both", "left", "right"]}, "railing_type": {"type": "string", "minLength": 1, "maxLength": 120}, "replace": {"type": "boolean"}}, ["stairs_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "flip_element",
        "description": "Voltea una puerta, ventana u otra instancia de familia: hand=true cambia la mano (lado de las bisagras), facing=true cambia la cara (hacia que lado abre). Indica al menos uno. Informa el estado final.",
        "inputSchema": _obj({"element_id": _ID, "hand": {"type": "boolean"}, "facing": {"type": "boolean"}}, ["element_id"]),
        "annotations": {"destructiveHint": False},
    },

]
TOOLS += [

    {
        "name": "create_opening_family",
        "description": (
            "Crea de una vez una familia de PUERTA o VENTANA propia (no hace falta biblioteca) a partir de la plantilla de Revit, con los tamanos indicados, la guarda en ~/.revit-mcp/families/ y la carga en el proyecto. "
            "'kind': door | window; 'name': nombre de la familia (letras, numeros, _ y -); 'sizes': de 1 a 20 tipos {width_m, height_m, name opcional}. "
            "Devuelve los 'type_id' para place_family_instance (con host_id = el muro; las ventanas con elevation_m). Se coloca en el proyecto activo o en 'document'. "
            "Si ya existe una familia con ese nombre en disco, elige otro nombre."
        ),
        "inputSchema": _obj({"kind": {"type": "string", "enum": ["door", "window"]}, "name": {"type": "string", "pattern": "^[A-Za-z0-9_\\-]{1,50}$", "minLength": 1, "maxLength": 50},
                             "sizes": {"type": "array", "minItems": 1, "maxItems": 20, "items": {"type": "object", "properties": {"width_m": {"type": "number", "minimum": 0.3, "maximum": 6},
                                       "height_m": {"type": "number", "minimum": 0.3, "maximum": 6}, "name": {"type": "string", "minLength": 1, "maxLength": 60}}, "required": ["width_m", "height_m"], "additionalProperties": False}}},
                            ["kind", "name", "sizes"]),
        "annotations": {"readOnlyHint": False, "destructiveHint": False, "idempotentHint": False},
    },

]
TOOLS += [

    {
        "name": "create_curtain_wall",
        "description": "Crea un muro cortina (fachada de vidrio) recto entre 'start' y 'end' ([x, y] en metros) sobre un nivel. 'height_m' (def. 3), 'columns' y 'rows' = paneles a lo largo y a lo alto (def. 1: un solo vidrio; se agregan lineas de rejilla iguales). 'wall_type' opcional (solo tipos de muro cortina; los 'CW ...' ya traen rejilla y montantes propios). Informa paneles y lineas.",
        "inputSchema": _obj({"level_id": _ID, "start": _POINT, "end": _POINT, "height_m": {"type": "number", "minimum": 0.3, "maximum": 100}, "columns": {"type": "integer", "minimum": 1, "maximum": 60},
                             "rows": {"type": "integer", "minimum": 1, "maximum": 60}, "wall_type": {"type": "string", "minLength": 1, "maxLength": 120}}, ["level_id", "start", "end"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_stairs_path",
        "description": "Crea una escalera con DESCANSO entre dos niveles siguiendo la linea central 'path': 3 puntos [x, y] = en L (inicio, esquina, fin; la esquina de ~90 grados) o 4 puntos = en U (inicio, esquina 1, esquina 2, fin; el tramo entre esquinas perpendicular y de al menos el ancho). 'width_m' (def. 1.2). El descanso mide el ancho y queda centrado en la esquina; las contrahuellas las fija Revit por la altura y los tramos se reparten en proporcion a su longitud. Devuelve las coordenadas reales de cada tramo, los barandales que pone Revit ('railings') y 'landing_kind' (con descanso 'dibujado' esa escalera no admite barandal; 'landing_note' dice por que).",
        "inputSchema": _obj({"base_level_id": _ID, "top_level_id": _ID, "path": {"type": "array", "minItems": 3, "maxItems": 4, "items": _POINT}, "width_m": {"type": "number", "minimum": 0.5, "maximum": 6}, "stairs_type": {"type": "string", "minLength": 1, "maxLength": 120, "description": "Tipo de escalera (list_types con Stairs); def.: el del proyecto"}}, ["base_level_id", "top_level_id", "path"]),
        "annotations": {"destructiveHint": False},
    },

]
# Instalaciones electricas y dibujo de detalle (Electrical.cs)
_COORD = {"type": "array", "minItems": 2, "maxItems": 2, "items": {"type": "number", "minimum": -10000, "maximum": 10000}}
TOOLS += [
    {
        "name": "create_electrical_family",
        "description": "Crea en una sola llamada una familia electrica (.rfa, ruta absoluta nueva) con caja 3D, SIMBOLO de planta y conector electrico. Va basada en nivel, no en cara: sirve aunque no haya plafon. 'kind': downlight, pendant, ceiling_light, strip_light, wall_light, exhaust_fan, receptacle, receptacle_gfci, receptacle_double, receptacle_220, switch, switch_3way, ac_unit, panel. 'load_va', 'voltage' y 'poles' ajustan el conector (def. 127 V 1 polo; 220 V 2 polos en receptacle_220, ac_unit y panel). 'symbol_m' = diametro del simbolo en metros reales (def. 0.12). 'length_m' para strip_light y ac_unit. 'drop_m' = linea invisible hacia abajo para que se vea en una planta cuyo plano de corte pasa por debajo (usa la altura de montaje). Despues: load_family y place_family_instance; las de muro apuntan a +y con rotation_deg=0.",
        "inputSchema": _obj({"path": {"type": "string", "minLength": 1}, "kind": {"type": "string", "enum": ["downlight", "pendant", "ceiling_light", "strip_light", "wall_light", "exhaust_fan", "receptacle", "receptacle_gfci", "receptacle_double", "receptacle_220", "switch", "switch_3way", "ac_unit", "panel"]},
                             "load_va": {"type": "number", "minimum": 0, "maximum": 1000000}, "voltage": {"type": "number", "minimum": 12, "maximum": 1000}, "poles": {"type": "integer", "minimum": 1, "maximum": 3},
                             "symbol_m": {"type": "number", "minimum": 0.03, "maximum": 1}, "length_m": {"type": "number", "minimum": 0.05, "maximum": 20}, "drop_m": {"type": "number", "minimum": 0, "maximum": 20},
                             "template": {"type": "string", "minLength": 1, "description": "Ruta .rft (def.: la plantilla metrica de Revit que corresponda)"}}, ["path", "kind"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "setup_panel",
        "description": "Prepara un tablero ya colocado para recibir circuitos: le asigna el sistema de distribucion (lo crea si falta), nombre, espacios e interruptor principal. Def. 220/127 V, phases=1, wires=3, que es como Revit maneja 2 fases + neutro. OJO: con phases=1 Revit suma tensiones a 180 grados; en 2 fases de una red de 220/127 (120 grados) la corriente del neutro se calcula aparte.",
        "inputSchema": _obj({"panel_id": _ID, "name": {"type": "string", "minLength": 1, "maxLength": 60}, "voltage_ll": {"type": "number", "minimum": 12, "maximum": 1000}, "voltage_lg": {"type": "number", "minimum": 12, "maximum": 1000},
                             "phases": {"type": "integer", "enum": [1, 3]}, "wires": {"type": "integer", "minimum": 2, "maximum": 4}, "slots": {"type": "integer", "minimum": 1, "maximum": 84}, "main_a": {"type": "number", "minimum": 1, "maximum": 6000}}, ["panel_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_circuit",
        "description": "Crea un circuito de fuerza con los elementos dados (misma tension y polos, con conector electrico y sin circuito previo) y opcionalmente lo conecta a 'panel_id' (antes: setup_panel), con interruptor 'rating_a' y nombre. Si un elemento no entra o el tablero no lo admite, no deja nada a medias.",
        "inputSchema": _obj({"element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 100}, "panel_id": _ID, "rating_a": {"type": "number", "minimum": 1, "maximum": 6000}, "name": {"type": "string", "minLength": 1, "maxLength": 100}}, ["element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "list_circuits",
        "description": "Lista los circuitos de fuerza (de todo el proyecto o de 'panel_id') con numero, polos, tension, carga total y por fase, corriente, interruptor, longitud y elementos. Sirve para revisar que cada salida quedo en su circuito y el balance de fases.",
        "inputSchema": _obj({"panel_id": _ID, "limit": _LIMIT}),
        "annotations": {"readOnlyHint": True},
    },
    {
        "name": "create_panel_schedule",
        "description": "Crea el cuadro de tablero nativo de Revit (panel schedule) de un tablero ya preparado con setup_panel.",
        "inputSchema": _obj({"panel_id": _ID, "name": {"type": "string", "minLength": 1, "maxLength": 100}}, ["panel_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_drafting_view",
        "description": "Crea una vista de dibujo (2D, sin modelo) para diagramas y detalles, p. ej. el diagrama unifilar. 'scale' = denominador (def. 1 = tamano real en papel). Dibuja con draw_detail_lines y create_text_note y colocala con place_view_on_sheet.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 100}, "scale": {"type": "integer", "minimum": 1, "maximum": 1000}}, ["name"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "draw_detail_lines",
        "description": "Dibuja lineas de detalle (solo en esa vista). 'curves': cada una {start, end} = recta, {start, mid, end} = arco por tres puntos, o {center, radius_m} = circulo. Coordenadas [x, y] en metros: del modelo en plantas; desde el origen de la vista en las demas. 'line_style' = nombre de un estilo de linea del proyecto (si no existe, el error lista los disponibles).",
        "inputSchema": _obj({"view_id": _ID, "curves": {"type": "array", "minItems": 1, "maxItems": 500, "items": {"type": "object", "properties": {"start": _COORD, "mid": _COORD, "end": _COORD, "center": _COORD, "radius_m": {"type": "number", "minimum": 0.0005, "maximum": 1000}}, "additionalProperties": False}},
                             "line_style": {"type": "string", "minLength": 1, "maxLength": 100}}, ["view_id", "curves"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_titleblock_family",
        "description": "Crea un cajetin sencillo (.rfa, ruta absoluta nueva) del tamano de hoja que pidas en mm (tabloide 432 x 279, 610 x 914...), con marco interior opcional ('border_mm'). Despues: load_family y create_sheet con title_block. No lleva rotulos automaticos (la API no permite crear etiquetas): rotula con create_text_note.",
        "inputSchema": _obj({"path": {"type": "string", "minLength": 1, "maxLength": 520}, "width_mm": {"type": "number", "minimum": 50, "maximum": 2000}, "height_mm": {"type": "number", "minimum": 50, "maximum": 2000},
                             "border_mm": {"type": "number", "minimum": 0, "maximum": 600}, "template": {"type": "string", "minLength": 1, "maxLength": 520}}, ["path", "width_mm", "height_mm"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "configure_view",
        "description": "Prepara una vista para plano (mejor sobre una copia hecha con duplicate_view): 'scale', 'crop' [x_min, y_min, x_max, y_max] en metros (plantas), 'discipline' (electrical deja la arquitectura en gris y resalta lo electrico), 'detail_level', 'cut_height_m' (altura del plano de corte), 'bottom_height_m' (hasta donde se ve hacia abajo; negativa para ver tuberia bajo la losa, con los pisos ocultos) y 'hide_categories'. OJO: suelta la plantilla de vista, y con 'crop' tambien la caja de referencia, porque mandarian sobre estos valores.",
        "inputSchema": _obj({"view_id": _ID, "scale": {"type": "integer", "minimum": 1, "maximum": 5000}, "crop": {"type": "array", "minItems": 4, "maxItems": 4, "items": {"type": "number", "minimum": -10000, "maximum": 10000}},
                             "discipline": {"type": "string", "enum": ["architectural", "structural", "mechanical", "electrical", "plumbing", "coordination"]}, "detail_level": {"type": "string", "enum": ["coarse", "medium", "fine"]},
                             "rotate_deg": {"type": "number", "minimum": -360, "maximum": 360, "description": "Gira el dibujo en la hoja hacia la izquierda (plantas); textos, cotas y etiquetas quedan horizontales. 90 = acostar una planta alargada"},
                             "cut_height_m": {"type": "number", "minimum": 0.05, "maximum": 20}, "bottom_height_m": {"type": "number", "minimum": -20, "maximum": 20}, "hide_categories": {"type": "array", "minItems": 1, "maxItems": 60, "items": {"type": "string", "minLength": 1, "maxLength": 100}}}, ["view_id"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_pipe_network",
        "description": "Crea una RED de tuberia completa en una sola operacion (un deshacer): 'segments' = tramos rectos {start, end, diameter_mm} con puntos [x, y, altura] en metros (altura sobre 'level_id'; negativa = bajo el piso). "
                       "Donde coinciden extremos une sola: codo, T, Y o T inclinada (ramal de 30 a 89 grados, p. ej. una bajada vertical sobre un tubo con pendiente; antes create_pipe_wye_family y load_family), cruz, reduccion o continuacion; un extremo que cae a medio tramo lo parte y pone la T. Cada tramo admite 'pipe_type' y 'system_type' propios (def.: los generales). "
                       "La pendiente va en las alturas (2 % = 0.02 m por metro). 'connect_elements': aparatos cuyos conectores libres se unen si un extremo cae en ellos. Si un punto no se puede unir no crea nada y dice cual y por que; con allow_unjoined=true lo deja sin accesorio y lo reporta en 'unjoined'. "
                       "Antes: list_pipe_types y, para que se lea en planta, configure_pipe_system. Despues: check_clashes.",
        "inputSchema": _obj({"level_id": _ID, "segments": {"type": "array", "minItems": 1, "maxItems": 300, "items": {"type": "object", "properties": {
                                 "start": _POINT3, "end": _POINT3, "diameter_mm": {"type": "number", "minimum": 5, "maximum": 2000}, "pipe_type": {"type": "string", "minLength": 1, "maxLength": 256}, "system_type": {"type": "string", "minLength": 1, "maxLength": 256}},
                                 "required": ["start", "end", "diameter_mm"], "additionalProperties": False}},
                             "pipe_type": {"type": "string", "minLength": 1}, "system_type": {"type": "string", "minLength": 1}, "tolerance_mm": {"type": "number", "minimum": 0.1, "maximum": 50},
                             "connect_elements": {"type": "array", "minItems": 1, "maxItems": 100, "items": _ID}, "allow_unjoined": {"type": "boolean"}}, ["level_id", "segments"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_pipe_wye_family",
        "description": "Crea la familia de una Y (yee) para tuberia: tubo principal recto y un ramal a 'angle_deg' (def. 45; con 89 sale una T para tubo con pendiente), con sus 3 conectores, y la guarda en 'folder' como 'Y 45 100x50.rfa' o 'T 89 100x50.rfa'. Hace falta porque Revit solo une ramales a 90 grados exactos. "
                       "Luego load_family; create_pipe_network la usa sola donde un ramal entra a ese angulo con esos diametros.",
        "inputSchema": _obj({"folder": {"type": "string", "minLength": 3, "maxLength": 500}, "main_diameter_mm": {"type": "number", "minimum": 10, "maximum": 1000}, "branch_diameter_mm": {"type": "number", "minimum": 10, "maximum": 1000}, "angle_deg": {"type": "integer", "minimum": 30, "maximum": 89}},
                            ["folder", "main_diameter_mm", "branch_diameter_mm"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_elements_graphics",
        "description": "Cambia SOLO en una vista el color, grosor (1 a 16), tipo de linea o semitono de elementos concretos (hasta 2000 ids); no toca el modelo ni otras vistas. 'reset' quita los cambios. Util para distinguir redes que Revit une en un mismo sistema (p. ej. ventilacion y drenaje).",
        "inputSchema": _obj({"view_id": _ID, "element_ids": {"type": "array", "items": _ID, "minItems": 1, "maxItems": 2000}, "color": {"type": "array", "minItems": 3, "maxItems": 3, "items": {"type": "integer", "minimum": 0, "maximum": 255}},
                             "line_weight": {"type": "integer", "minimum": 1, "maximum": 16}, "line_pattern": {"type": "string", "minLength": 1, "maxLength": 100}, "halftone": {"type": "boolean"}, "reset": {"type": "boolean"},
                             "cut_fill": {"type": "array", "minItems": 3, "maxItems": 3, "items": {"type": "integer", "minimum": 0, "maximum": 255}, "description": "Relleno solido [r, g, b] de lo que corta la vista (muros y losas en plantas y cortes)"}}, ["view_id", "element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "configure_pipe_system",
        "description": "Crea o ajusta un tipo de sistema de tuberia para que se distinga en planta y 3D: 'name', 'classification' (cold_water, hot_water, sanitary, vent, other; solo al crearlo), 'color' [r, g, b], 'abbreviation' (AF, AC, AN...), 'line_pattern' (nombre de un tipo de linea del proyecto o 'solid') y 'line_weight' (1 a 16). 'calculate_flow': false apaga el calculo de flujo de Revit y sus advertencias (util si el calculo se hace aparte o faltan aparatos con conector). "
                       "Mejor crear sistemas propios que cambiar los de la plantilla. Luego usa ese nombre como 'system_type'.",
        "inputSchema": _obj({"name": {"type": "string", "minLength": 1, "maxLength": 80}, "classification": {"type": "string", "enum": ["cold_water", "hot_water", "sanitary", "vent", "other"]},
                             "color": {"type": "array", "minItems": 3, "maxItems": 3, "items": {"type": "integer", "minimum": 0, "maximum": 255}}, "abbreviation": {"type": "string", "minLength": 1, "maxLength": 20},
                             "line_pattern": {"type": "string", "minLength": 1, "maxLength": 100}, "line_weight": {"type": "integer", "minimum": 1, "maximum": 16}, "calculate_flow": {"type": "boolean"}}, ["name"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_room_separation",
        "description": "Crea limites de habitacion (lineas, no muros) sobre un nivel para dividir un espacio abierto, p. ej. cocina / sala / pasillo, antes de create_room. 'lines' = [{start, end}] en metros; los extremos deben llegar a los muros.",
        "inputSchema": _obj({"level_id": _ID, "lines": {"type": "array", "minItems": 1, "maxItems": 100, "items": {"type": "object", "properties": {"start": _POINT, "end": _POINT}, "required": ["start", "end"], "additionalProperties": False}}}, ["level_id", "lines"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_dimension_chain",
        "description": "Crea una cadena de cotas reales en una planta, corte o alzado. 'axis' = eje que se mide (x, y, z); 'at' = posiciones en metros del modelo sobre ese eje (2 = una cota; mas = cadena); 'line_at' = donde va la linea de cota sobre el otro eje de la vista (en plantas la otra coordenada; en cortes z, o x/y si mides alturas). "
                       "En cada posicion busca que acotar: niveles, rejillas, centros y bordes de puertas y ventanas, caras de muros, losas y cubiertas. Si en alguna no hay nada (tolerancia 5 mm) no crea nada y dice que hay cerca; si la cota no mide lo pedido, tampoco la deja. 'units' m (def.), cm o mm; 'text_mm' altura del texto. Los textos que no caben en su tramo se levantan ('lift_small' false lo evita, 'lift_side' -1 los pone del otro lado).",
        "inputSchema": _obj({"view_id": _ID, "axis": {"type": "string", "enum": ["x", "y", "z"]}, "at": {"type": "array", "minItems": 2, "maxItems": 60, "items": {"type": "number", "minimum": -10000, "maximum": 10000}}, "line_at": {"type": "number", "minimum": -10000, "maximum": 10000},
                             "units": {"type": "string", "enum": ["m", "cm", "mm"]}, "text_mm": {"type": "number", "minimum": 0.5, "maximum": 20}, "tolerance_m": {"type": "number", "minimum": 0.0005, "maximum": 0.1},
                             "element_ids": {"type": "array", "minItems": 1, "maxItems": 500, "items": _ID, "description": "Limita la busqueda a estos elementos"}, "lift_small": {"type": "boolean"}, "lift_side": {"type": "integer", "enum": [1, -1]}}, ["view_id", "axis", "at", "line_at"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "create_spot_elevation",
        "description": "Pone cotas de nivel reales (N.P.T. +2.50) sobre la cara superior de las losas. En plantas 'points' son [x, y] del modelo; en cortes [x o y del modelo, altura]. 'prefix' (def. 'N.P.T. '), 'units' (def. m), 'text_mm' y 'symbol' (parte del nombre de un simbolo de list_types SpotElevSymbols). El valor sale del modelo y cambia con el. 'on_levels' true (cortes): la pone sobre la linea del nivel que este a esa altura; con 'prefix' sirve para rotular el nivel en metros (p. ej. 'Primer Nivel '). Devuelve el valor que Revit rotula.",
        "inputSchema": _obj({"view_id": _ID, "points": {"type": "array", "minItems": 1, "maxItems": 60, "items": _POINT}, "prefix": {"type": "string", "maxLength": 30}, "units": {"type": "string", "enum": ["m", "cm", "mm"]},
                             "text_mm": {"type": "number", "minimum": 0.5, "maximum": 20}, "symbol": {"type": "string", "minLength": 1, "maxLength": 100}, "tolerance_m": {"type": "number", "minimum": 0.001, "maximum": 0.5}, "on_levels": {"type": "boolean"}}, ["view_id", "points"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "edit_floor_boundary",
        "description": "Cambia el contorno de un suelo existente (un solo contorno recto, sin huecos) por 'boundary' [[x, y], ...] en metros, conservando el elemento, su tipo y su altura. Devuelve el area antes y despues.",
        "inputSchema": _obj({"floor_id": _ID, "boundary": {"type": "array", "items": _POINT, "minItems": 3, "maxItems": 200}}, ["floor_id", "boundary"]),
        "annotations": {"destructiveHint": True},
    },
    {
        "name": "join_elements",
        "description": "Une la geometria de 'element_id' con 'element_ids' (losa con sus muros, p. ej.) para que en corte no se vean encimados. 'cuts' (def. true): element_id recorta a los demas. No mueve nada.",
        "inputSchema": _obj({"element_id": _ID, "element_ids": {"type": "array", "minItems": 1, "maxItems": 200, "items": _ID}, "cuts": {"type": "boolean"}}, ["element_id", "element_ids"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "set_level_extents",
        "description": "Ajusta en UN corte o alzado hasta donde llegan las lineas de nivel ('from_m' y 'to_m' = coordenada x o y del modelo) y de que lado llevan simbolo ('symbol': right, left, both, none; visto en la vista). Solo cambia esa vista. 'level_ids' opcional.",
        "inputSchema": _obj({"view_id": _ID, "from_m": {"type": "number", "minimum": -10000, "maximum": 10000}, "to_m": {"type": "number", "minimum": -10000, "maximum": 10000}, "symbol": {"type": "string", "enum": ["right", "left", "both", "none"]},
                             "level_ids": {"type": "array", "minItems": 1, "maxItems": 100, "items": _ID}}, ["view_id", "from_m", "to_m"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "extract_family",
        "description": "Guarda en un .rfa nuevo ('path', ruta absoluta que no exista) una copia de una familia ya cargada en el proyecto ('family' = nombre exacto de list_families o de list_types), p. ej. para modificarla y cargarla con otro nombre. No cambia el proyecto.",
        "inputSchema": _obj({"family": {"type": "string", "minLength": 1, "maxLength": 200}, "path": {"type": "string", "minLength": 1, "maxLength": 520}}, ["family", "path"]),
        "annotations": {"destructiveHint": False},
    },
    {
        "name": "replace_text",
        "description": "Corrige notas de texto de una vista o lamina: cambia 'find' por 'replace' dentro de la nota que lo contiene. Falla si no hay ninguna o si el numero de notas no es 'expected' (def. 1). Devuelve el texto antes y despues.",
        "inputSchema": _obj({"view_id": _ID, "find": {"type": "string", "minLength": 1, "maxLength": 1000}, "replace": {"type": "string", "maxLength": 1000}, "expected": {"type": "integer", "minimum": 1, "maximum": 200}}, ["view_id", "find", "replace"]),
        "annotations": {"destructiveHint": False},
    },
]
# Todas las tools (salvo get_context) aceptan 'document': titulo o ruta de un documento abierto distinto del activo.
NO_DOCUMENT_TOOLS = ("get_context", "open_project", "create_project", "create_family", "create_electrical_family", "create_titleblock_family", "create_pipe_wye_family", "list_family_templates")
# Modo solo lectura (REVIT_MCP_READ_ONLY=1): solo consulta, abrir, copia de seguridad, seleccionar y cerrar sin guardar.
READ_ONLY = os.environ.get("REVIT_MCP_READ_ONLY", "").strip().lower() in ("1", "true", "si", "yes")
READ_ONLY_EXTRA = ("open_project", "backup_project", "select_elements", "close_project")
_DOCUMENT = {"type": "string", "minLength": 1, "description": "Titulo o ruta del documento (def.: el activo). Ver get_context."}
for _t in TOOLS:
    if _t["name"] not in NO_DOCUMENT_TOOLS:
        _t["inputSchema"]["properties"]["document"] = _DOCUMENT
    if _t["name"] in DRY_RUN_TOOLS:
        _t["inputSchema"]["properties"]["dry_run"] = {"type": "boolean", "description": "true = simular: ejecuta y revierte; no deja cambios y devuelve lo que habria pasado."}
    # Tope de longitud para todo texto (rutas 520, resto 256): evita entradas absurdas hacia Revit.
    for _k, _p in _t["inputSchema"]["properties"].items():
        if _p.get("type") == "string":
            _p.setdefault("maxLength", 520 if _k in ("path", "template", "document") else 256)
MAX_SCALAR_TEXT = 4096   # valor de set_parameter (sin tipo fijo)
TOOLS_BY_NAME = {t["name"]: t for t in TOOLS}


def _allowed_read_only(tool):
    return tool["annotations"].get("readOnlyHint") is True or tool["name"] in READ_ONLY_EXTRA


def visible_tools():
    return [t for t in TOOLS if not READ_ONLY or _allowed_read_only(t)]


# --------------------------------------------------------------------------
# Validacion minima de argumentos (sin jsonschema)
# --------------------------------------------------------------------------
def _check_value(path, schema, value):
    t = schema.get("type")
    if isinstance(t, list):  # union de tipos, p. ej. ["number", "string"] (medidas de add_family_block)
        if isinstance(value, bool) and "boolean" not in t:
            raise ToolError("'%s' debe ser %s." % (path, " o ".join(t)))
        for cand in t:
            ok = (cand == "number" and isinstance(value, (int, float)) and not isinstance(value, bool)) \
                or (cand == "integer" and isinstance(value, int) and not isinstance(value, bool)) \
                or (cand == "string" and isinstance(value, str)) \
                or (cand == "boolean" and isinstance(value, bool))
            if ok:
                _check_value(path, dict(schema, type=cand), value)
                return
        raise ToolError("'%s' debe ser %s." % (path, " o ".join(t)))
    if t is None:  # cualquier escalar
        if not isinstance(value, (str, int, float, bool)):
            raise ToolError("'%s' debe ser texto, numero o booleano." % path)
        if isinstance(value, float) and (value != value or value in (float("inf"), float("-inf"))):
            raise ToolError("'%s' debe ser un numero finito." % path)
        if isinstance(value, str) and len(value) > MAX_SCALAR_TEXT:
            raise ToolError("'%s' admite como maximo %d caracteres." % (path, MAX_SCALAR_TEXT))
        return
    if t == "string":
        if not isinstance(value, str):
            raise ToolError("'%s' debe ser texto." % path)
        if "enum" in schema and value not in schema["enum"]:
            raise ToolError("'%s' debe ser uno de: %s." % (path, ", ".join(schema["enum"])))
        if "pattern" in schema and not re.match(schema["pattern"], value):
            raise ToolError("'%s' tiene un formato invalido." % path)
        if len(value) < schema.get("minLength", 0):
            raise ToolError("'%s' no puede estar vacio." % path)
        if len(value) > schema.get("maxLength", 10 ** 9):
            raise ToolError("'%s' admite como maximo %d caracteres." % (path, schema["maxLength"]))
    elif t == "integer":
        if isinstance(value, bool) or not isinstance(value, int):
            raise ToolError("'%s' debe ser un entero." % path)
        if "enum" in schema and value not in schema["enum"]:
            raise ToolError("'%s' debe ser uno de: %s." % (path, ", ".join(map(str, schema["enum"]))))
        if "minimum" in schema and value < schema["minimum"]:
            raise ToolError("'%s' debe ser >= %s." % (path, schema["minimum"]))
        if "maximum" in schema and value > schema["maximum"]:
            raise ToolError("'%s' debe ser <= %s." % (path, schema["maximum"]))
    elif t == "number":
        if isinstance(value, bool) or not isinstance(value, (int, float)):
            raise ToolError("'%s' debe ser un numero." % path)
        if value != value or value in (float("inf"), float("-inf")):
            raise ToolError("'%s' debe ser un numero finito." % path)
        if "minimum" in schema and value < schema["minimum"]:
            raise ToolError("'%s' debe ser >= %s." % (path, schema["minimum"]))
        if "maximum" in schema and value > schema["maximum"]:
            raise ToolError("'%s' debe ser <= %s." % (path, schema["maximum"]))
    elif t == "boolean":
        if not isinstance(value, bool):
            raise ToolError("'%s' debe ser true/false." % path)
    elif t == "object":
        if not isinstance(value, dict):
            raise ToolError("'%s' debe ser un objeto." % path)
        props = schema.get("properties")
        if props is not None:   # objeto con forma declarada (p. ej. las capas de create_layered_type)
            for req in schema.get("required", []):
                if req not in value:
                    raise ToolError("Falta '%s.%s'." % (path, req))
            for k, v in value.items():
                if k not in props:
                    raise ToolError("'%s' no admite el campo '%s'." % (path, k))
                _check_value("%s.%s" % (path, k), props[k], v)
    elif t == "array":
        if not isinstance(value, list):
            raise ToolError("'%s' debe ser una lista." % path)
        if len(value) < schema.get("minItems", 0):
            raise ToolError("'%s' necesita al menos %d elemento(s)." % (path, schema["minItems"]))
        if len(value) > schema.get("maxItems", 10**9):
            raise ToolError("'%s' admite como maximo %d elementos." % (path, schema["maxItems"]))
        for i, item in enumerate(value):
            _check_value("%s[%d]" % (path, i), schema["items"], item)


BATCH_TOOLS = ("set_level_extents", "create_room_separation", "create_dimension_chain", "create_spot_elevation", "join_elements", "replace_text", "tag_elements", "create_pipe_network", "configure_pipe_system", "set_elements_graphics", "configure_view", "setup_panel", "create_circuit", "create_panel_schedule", "create_drafting_view", "draw_detail_lines", "create_level", "create_wall", "create_floor", "create_room", "create_sheet",
               "set_parameter", "delete_elements", "load_family", "place_family_instance", "create_pipe", "create_wall_loop",
               "place_view_on_sheet", "create_section", "create_schedule", "create_elevation", "create_dimension", "route_pipe", "connect_branch", "create_grid", "duplicate_view", "create_material", "create_type_with_material", "create_view_3d", "create_mesh_shape", "set_elements_visibility", "create_layered_type", "create_text_note", "layout_sheet", "move_elements", "copy_elements", "rotate_elements", "create_column", "create_roof",
               "add_family_block", "add_family_box", "add_family_extrusion", "add_family_revolve", "add_family_sweep",
               "add_family_blend", "add_family_parameter", "set_family_formula", "add_family_type", "set_family_type")
REF_RE = re.compile(r"^\$(\d{1,2})\.([A-Za-z_][A-Za-z0-9_]{0,40})$")


def _stand_in(value, schema, index, where):
    """Sustituye referencias '$N.campo' por un valor valido del tipo esperado (solo para validar)."""
    if isinstance(value, str):
        m = REF_RE.match(value)
        if m:
            if int(m.group(1)) >= index:
                raise ToolError("%s: la referencia %s debe apuntar a una operacion anterior." % (where, value))
            t = schema.get("type")
            if isinstance(t, list):   # union, p. ej. ["number", "string"] en add_family_block
                t = t[0]
            return 0 if t in ("integer", "number") else "x"
    elif isinstance(value, list) and schema.get("type") == "array":
        return [_stand_in(v, schema.get("items", {}), index, where) for v in value]
    elif isinstance(value, dict):     # p. ej. route_pipe: {"from": {"element_id": "$0.id"}}
        props = schema.get("properties", {})
        return {k: _stand_in(v, props.get(k, {}), index, where) for k, v in value.items()}
    return value


def _validate_batch(args):
    for i, op in enumerate(args["operations"]):
        where = "operations[%d]" % i
        if set(op) - {"tool", "arguments"} or "tool" not in op:
            raise ToolError("%s debe ser {tool, arguments}." % where)
        name = op["tool"]
        if name not in BATCH_TOOLS:
            raise ToolError("%s: la tool '%s' no se admite en batch_execute (admitidas: %s)."
                            % (where, name, ", ".join(BATCH_TOOLS)))
        a = op.get("arguments", {})
        if not isinstance(a, dict) or "document" in a:
            raise ToolError("%s: 'arguments' debe ser un objeto sin 'document' (usa el de batch_execute)." % where)
        tool = TOOLS_BY_NAME[name]
        props = tool["inputSchema"]["properties"]
        checked = {k: _stand_in(v, props.get(k, {}), i, where) for k, v in a.items()}
        try:
            validate_args(tool, checked)
        except ToolError as exc:
            raise ToolError("%s (%s): %s" % (where, name, exc))


def validate_args(tool, args):
    schema = tool["inputSchema"]
    props = schema["properties"]
    if not isinstance(args, dict):
        raise ToolError("Los argumentos deben ser un objeto.")
    for key in schema["required"]:
        if key not in args:
            raise ToolError("Falta el argumento obligatorio '%s'." % key)
    for key, value in args.items():
        if key not in props:
            raise ToolError("Argumento desconocido '%s'." % key)
        _check_value(key, props[key], value)
    if tool["name"] == "draw_detail_lines":
        for i, c in enumerate(args["curves"]):
            if set(c) not in ({"start", "end"}, {"start", "mid", "end"}, {"center", "radius_m"}):
                raise ToolError("curves[%d]: usa {start, end}, {start, mid, end} o {center, radius_m}." % i)
    if tool["name"] == "batch_execute":
        _validate_batch(args)
    if tool["name"] in ("delete_elements", "close_project") and args.get("confirm") is not True:
        raise ToolError("%s requiere confirm=true. Confirma antes con el usuario." % tool["name"])


# --------------------------------------------------------------------------
# Cliente de named pipe hacia el add-in de Revit
#
# Sin red ni token: el pipe solo admite al usuario actual de Windows (ACL en el add-in).
# Protocolo: una peticion JSON por linea por conexion -> una respuesta JSON por linea.
# --------------------------------------------------------------------------
PIPE_NAME_RE = re.compile(r"^revit-mcp-\d+-[0-9a-f]{32}$")


def _check_pipe_name(name):
    # El nombre viene de un archivo o del entorno: solo se aceptan pipes con la forma del add-in,
    # para que nunca se escriba una peticion en un pipe ajeno.
    if not isinstance(name, str) or not PIPE_NAME_RE.match(name):
        raise ToolError("Nombre de pipe no valido: %r." % (name,))
    return name


def _pipe_roundtrip(pipe_name, payload, timeout):
    """Envia 'payload' (dict) por el pipe y devuelve la respuesta (dict). Lanza OSError/TimeoutError."""
    box = {}

    def open_pipe():
        # Si todas las instancias del pipe estan ocupadas (o en la ventana entre aceptar y crear la siguiente)
        # Windows responde "pipe ocupado": se reintenta en vez de darlo por perdido. Si el pipe no existe
        # (Revit cerrado) se falla tras una breve gracia: justo despues de operaciones pesadas (p. ej. deshacer) el
        # servidor puede tardar un instante en volver a escuchar.
        deadline = time.monotonic() + min(timeout, 10.0)
        gone_until = time.monotonic() + 3.0
        while True:
            try:
                return open(r"\\.\pipe\%s" % pipe_name, "r+b", buffering=0)
            except FileNotFoundError:
                if time.monotonic() >= gone_until:
                    raise
                time.sleep(0.1)
            except OSError as exc:
                busy = getattr(exc, "winerror", None) in (231, 232) or exc.errno in (errno.EBUSY, errno.EINVAL)
                if not busy or time.monotonic() >= deadline:
                    raise
                time.sleep(0.05)

    def work():
        try:
            with open_pipe() as pipe:
                pipe.write(json.dumps(payload).encode("utf-8") + b"\n")
                data = b""
                while not data.endswith(b"\n"):
                    chunk = pipe.read(65536)
                    if not chunk:
                        break
                    data += chunk
            box["raw"] = data.decode("utf-8", "replace").strip()
        except BaseException as exc:  # se reenvia al hilo principal
            box["exc"] = exc

    worker = threading.Thread(target=work, daemon=True)
    worker.start()
    worker.join(timeout)
    if worker.is_alive():
        raise TimeoutError("Revit no respondio en %s s" % timeout)
    if "exc" in box:
        raise box["exc"]
    if not box.get("raw"):
        raise ConnectionError("El add-in cerro la conexion sin responder")
    return json.loads(box["raw"])


def _ping(pipe_name):
    """True si en ese pipe responde el add-in de Revit MCP."""
    try:
        return _pipe_roundtrip(pipe_name, {"method": "ping"}, 2.0).get("service") == "revit-mcp"
    except (OSError, ValueError, AttributeError, TimeoutError, ConnectionError):
        return False


def _existing_pipes():
    """Nombres de los pipes que existen ahora mismo en Windows (None si no se puede consultar)."""
    try:
        return set(os.listdir("\\\\.\\pipe\\"))
    except OSError:
        return None


def _discover_pipe():
    """Busca la instancia de Revit viva mas reciente (cada add-in escribe instances/<pid>.json).

    Si Revit se cierra a la fuerza su archivo se queda. Solo se hace ping a los pipes que existen: hacerlo a cada
    archivo viejo costaba 2 s por archivo EN CADA LLAMADA (26 s con 13 archivos)."""
    directory = os.environ.get("REVIT_MCP_INSTANCES_DIR", DEFAULT_INSTANCES_DIR)
    try:
        names = os.listdir(directory)
    except OSError:
        return None
    candidates = []
    for name in names:
        if not name.endswith(".json"):
            continue
        try:
            with open(os.path.join(directory, name), "r", encoding="utf-8") as fh:
                info = json.load(fh)
            pipe = info["pipe"]
            started = str(info.get("started", ""))
        except (OSError, ValueError, KeyError, TypeError):
            continue
        if not isinstance(pipe, str) or not PIPE_NAME_RE.match(pipe):
            continue
        candidates.append((started, pipe))
    for attempt in range(3):                # breve gracia: tras una operacion pesada el pipe puede tardar en volver
        existing = _existing_pipes()
        for _, pipe in sorted(candidates, reverse=True):      # la mas reciente primero
            if (existing is None or pipe in existing) and _ping(pipe):
                return pipe
        if not candidates or existing is None:
            break
        if attempt < 2:
            time.sleep(0.3)
    return None


def _pipe_name():
    name = os.environ.get("REVIT_MCP_PIPE") or _discover_pipe()
    if not name:
        raise ToolError(
            "No se encontro ninguna instancia de Revit con el add-in activo. Abre Revit 2025, "
            "acepta el aviso del complemento (Cargar una vez / siempre) y carga un proyecto."
        )
    return _check_pipe_name(name)


# Operaciones que en un proyecto real pasan facilmente de 30 s. Misma lista que SlowMethods en el add-in, que responde
# a los 170 s; aqui se espera un poco mas para recibir SU mensaje y no un corte generico.
SLOW_TOOLS = ("open_project", "create_project", "close_project", "save_project", "backup_project", "create_family", "create_electrical_family", "create_titleblock_family", "create_pipe_wye_family", "save_family",
              "load_family", "link_revit_file", "import_cad", "export_document", "export_view_image", "batch_execute", "create_pipe_network",
              "create_mesh_shape", "review_model", "check_clashes", "snapshot_model", "compare_snapshots")
MAX_REQUEST_BYTES = 1_000_000   # limite del add-in


def _timeout_for(method):
    if os.environ.get("REVIT_MCP_TIMEOUT"):
        return float(os.environ["REVIT_MCP_TIMEOUT"])
    return 180.0 if method in SLOW_TOOLS else 30.0


def call_revit(method, params):
    if len(json.dumps({"method": method, "params": params})) + 1 > MAX_REQUEST_BYTES:
        raise ToolError("La peticion supera 1 MB: divide los datos en varias llamadas.")
    pipe_name = _pipe_name()
    timeout = _timeout_for(method)
    try:
        data = _pipe_roundtrip(pipe_name, {"method": method, "params": params}, timeout)
    except ValueError:
        raise ToolError("Respuesta no valida desde Revit.")
    except (OSError, TimeoutError, ConnectionError) as exc:
        raise ToolError(
            "No se pudo contactar con Revit (%s). Verifica que Revit este abierto con el add-in "
            "cargado y que no haya un dialogo abierto en Revit." % exc
        )
    notices = _notices_of(data)
    if isinstance(data, dict) and data.get("ok") is False:
        text = str(data.get("error", "Error desconocido en Revit"))
        extra = _notices_text(notices)
        raise ToolError("Revit respondio con error: " + text + ("\n" + extra if extra else ""))
    result = data.get("result") if isinstance(data, dict) and "result" in data else data
    return result, notices


def _loads_or_none(raw):
    try:
        return json.loads(raw)
    except ValueError:
        return None


def _notices_of(data):
    if not isinstance(data, dict):
        return {}
    return {k: data[k] for k in NOTICE_KEYS if k in data}


def _notices_text(notices):
    if not notices:
        return ""
    return "Avisos de Revit: " + json.dumps(notices, ensure_ascii=False)


def _extract_error(raw):
    try:
        data = json.loads(raw)
        if isinstance(data, dict):
            return str(data.get("error") or data.get("message") or "") or None
    except ValueError:
        pass
    return None


EXPORT_DIR = os.path.join(os.path.expanduser("~"), ".revit-mcp", "exports")   # la misma que usa el add-in
MAX_IMAGE_BYTES = 8 * 1024 * 1024


def _read_exported_image(path):
    """Lee el PNG que Revit dejo en la carpeta de exportaciones (solo ahi), lo devuelve como bloque MCP y lo borra."""
    try:
        full = os.path.abspath(path)
        if os.path.dirname(full).lower() != os.path.abspath(EXPORT_DIR).lower() or \
                not re.match(r"^revit_mcp_view_\d+_\d+.*\.png$", os.path.basename(full), re.I):
            log("imagen fuera de la carpeta de exportaciones: ignorada")
            return None
        if os.path.getsize(full) > MAX_IMAGE_BYTES:
            return None
        with open(full, "rb") as fh:
            data = base64.b64encode(fh.read()).decode("ascii")
        try:
            os.remove(full)
        except OSError:
            pass
        return {"type": "image", "data": data, "mimeType": "image/png"}
    except OSError:
        return None


PROFILES_DIR = os.environ.get("REVIT_MCP_PROFILES") or os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "profiles")
PROFILE_NAME_RE = re.compile(r"^[A-Za-z0-9_\-]{1,40}$")
# Perfiles: solo herramientas de creacion, nunca borrar/abrir/cerrar.
PROFILE_TOOLS = ("create_level", "create_wall", "create_floor", "create_grid", "create_material", "create_type_with_material", "create_layered_type",
                 "create_view_3d", "create_roof", "create_column", "create_sheet", "create_text_note", "add_project_parameter", "duplicate_view")


def _load_profile(name):
    if not PROFILE_NAME_RE.match(name or ""):
        raise ToolError("Nombre de perfil invalido (1-40: letras, numeros, _ y -).")
    path = os.path.join(PROFILES_DIR, name + ".json")
    if not os.path.isfile(path):
        raise ToolError("No existe el perfil '%s' (usa list_profiles)." % name)
    if os.path.getsize(path) > 200000:
        raise ToolError("El perfil es demasiado grande (max 200 KB).")
    try:
        with open(path, encoding="utf-8") as fh:
            prof = json.load(fh)
    except ValueError as ex:
        raise ToolError("El perfil '%s' no es JSON valido: %s" % (name, ex))
    steps = prof.get("steps") if isinstance(prof, dict) else None
    if not isinstance(steps, list) or not 1 <= len(steps) <= 200:
        raise ToolError("El perfil debe tener 'steps' (1 a 200 pasos).")
    for i, st in enumerate(steps, 1):
        if not isinstance(st, dict) or st.get("tool") not in PROFILE_TOOLS or not isinstance(st.get("arguments", {}), dict):
            raise ToolError("Paso %d del perfil: 'tool' debe ser una de: %s." % (i, ", ".join(PROFILE_TOOLS)))
        validate_args(TOOLS_BY_NAME[st["tool"]], st.get("arguments", {}))
    return prof, steps


def _list_profiles():
    out = []
    if os.path.isdir(PROFILES_DIR):
        for fn in sorted(os.listdir(PROFILES_DIR)):
            if fn.endswith(".json") and PROFILE_NAME_RE.match(fn[:-5]):
                try:
                    prof, steps = _load_profile(fn[:-5])
                    out.append({"name": fn[:-5], "description": prof.get("description", ""), "steps": len(steps)})
                except ToolError as ex:
                    out.append({"name": fn[:-5], "error": str(ex)})
    return {"folder": PROFILES_DIR, "profiles": out}


def _apply_profile(arguments):
    prof, steps = _load_profile(arguments["profile"])
    done = []
    for i, st in enumerate(steps, 1):
        args = dict(st.get("arguments", {}))
        if arguments.get("dry_run"):   # los pasos dependen unos de otros (materiales -> tipos): solo se valida y se muestra el plan
            done.append({"step": i, "tool": st["tool"], "ok": True, "would_run_with": args})
            continue
        if "document" in arguments and "document" in TOOLS_BY_NAME[st["tool"]]["inputSchema"]["properties"]:
            args["document"] = arguments["document"]
        try:
            result, _ = call_revit(st["tool"], args)
            done.append({"step": i, "tool": st["tool"], "ok": True})
        except ToolError as ex:
            done.append({"step": i, "tool": st["tool"], "ok": False, "error": str(ex)})
            if not arguments.get("continue_on_error"):
                return {"profile": arguments["profile"], "completed": sum(1 for d in done if d["ok"]), "stopped_at": i, "steps": done,
                        "note": "Se detuvo en el primer error. Lo ya creado sigue en el modelo (undo_last_action revierte el ultimo paso)."}
    out = {"profile": arguments["profile"], "completed": sum(1 for d in done if d["ok"]), "total": len(steps), "steps": done}
    if arguments.get("dry_run"):
        out["note"] = "SIMULACION: los pasos se validaron pero no se ejecutaron (dependen unos de otros). El modelo no cambio."
    return out



def _norm(txt):
    import unicodedata
    return unicodedata.normalize("NFKD", str(txt)).encode("ascii", "ignore").decode().lower().replace("\ufffd", "").strip()


def _create_opening_family(arguments):
    """Macro: plantilla de puerta/ventana -> tipos con tamanos -> guardar en ~/.revit-mcp/families -> cargar en el proyecto."""
    kind, name = arguments["kind"], arguments["name"]
    sizes = arguments["sizes"]
    ctx, _ = call_revit("get_context", {})
    projects = [d for d in ctx.get("documents", []) if not d.get("is_family")]
    target = arguments.get("document")
    if target is None:
        active = [d for d in projects if d.get("is_active")]
        if not active:
            raise ToolError("No hay un proyecto activo donde cargar la familia: abre uno o indica 'document'.")
        target = active[0]["title"]
    words = ("puerta", "door") if kind == "door" else ("ventana", "window")
    ok_names = {"puerta metrica", "metric door", "door", "puerta"} if kind == "door" else {"ventana metrica", "metric window", "window", "ventana"}
    cands = []
    for q in words:
        res, _ = call_revit("list_family_templates", {"query": q, "limit": 50})
        cands += [t["name"] for t in res.get("templates", [])]
    tpl = next((n for n in cands if _norm(n) in ok_names), None)
    if tpl is None:
        raise ToolError("No encontre la plantilla de %s entre: %s" % (kind, ", ".join(cands) or "(ninguna)"))
    folder = os.path.join(os.path.expanduser("~"), ".revit-mcp", "families")
    os.makedirs(folder, exist_ok=True)
    path = os.path.join(folder, name + ".rfa")
    if os.path.exists(path):
        raise ToolError("Ya existe %s: elige otro 'name' (no se sobrescribe nada)." % path)
    tnames = [sz.get("name") or ("%.2f x %.2f" % (sz["width_m"], sz["height_m"])) for sz in sizes]
    for tn in tnames:
        if tnames.count(tn) > 1:
            raise ToolError("Nombre de tipo repetido: '%s' (cambia el tamano o indica 'name' distintos)." % tn)
    fam, _ = call_revit("create_family", {"path": path, "template": tpl})
    title = fam["title"]
    completed = False
    try:
        info, _ = call_revit("get_family_info", {"document": title})
        pnames = [p["name"] for p in info.get("parameters", [])]
        pw = next((n for n in pnames if _norm(n) in ("anchura", "width", "ancho")), None)
        ph = next((n for n in pnames if _norm(n) in ("altura", "height", "alto")), None)
        if not pw or not ph:
            raise ToolError("La plantilla no tiene parametros de ancho/alto reconocibles: %s" % ", ".join(pnames[:20]))
        for i, (sz, tname) in enumerate(zip(sizes, tnames)):
            call_revit("add_family_type", {"name": tname, "values": {pw: sz["width_m"], ph: sz["height_m"]}, "document": title, **({"rename_current": True} if i == 0 else {})})
        saved, _ = call_revit("save_family", {"document": title, "load_into": target})
        completed = True
    finally:
        try:
            call_revit("close_project", {"confirm": True, "save": False, "document": title})
        except ToolError:
            pass
        if not completed:   # el .rfa es nuestro y quedo a medias: se quita para poder reintentar con el mismo nombre
            try:
                os.remove(path)
            except OSError:
                pass
    fams, _ = call_revit("list_families", {"name_contains": name, "document": target})
    types = {}
    for f in fams.get("families", []):
        if f.get("name") == name or _norm(f.get("name", "")) == _norm(name):
            types = {t["name"]: t["id"] for t in f.get("types", [])}
    return {"family": name, "kind": kind, "file": path, "loaded_into": target, "types": types,
            "note": "Coloca con place_family_instance(type_id, level_id, point, host_id=<muro>)" + (", elevation_m=0.9 para ventanas." if kind == "window" else ".")}


def run_tool(name, arguments):
    tool = TOOLS_BY_NAME.get(name)
    if tool is None:
        raise ToolError("Tool desconocida: %s" % name)
    if READ_ONLY and not _allowed_read_only(tool):
        raise ToolError("Modo solo lectura (REVIT_MCP_READ_ONLY=1): '%s' esta desactivada." % name)
    validate_args(tool, arguments)
    if name == "list_profiles":
        return [json.dumps(_list_profiles(), ensure_ascii=False, indent=2)]
    if name == "apply_profile":
        return [json.dumps(_apply_profile(arguments), ensure_ascii=False, indent=2)]
    if name == "create_opening_family":
        return [json.dumps(_create_opening_family(arguments), ensure_ascii=False, indent=2)]
    if READ_ONLY and name == "close_project" and arguments.get("save") is not False:
        raise ToolError("Modo solo lectura: close_project solo con save=false (no se guarda nada).")
    result, notices = call_revit(name, arguments)
    image_block = None
    if name == "export_view_image" and isinstance(result, dict) and result.get("image_path"):
        image_block = _read_exported_image(result.pop("image_path"))
        result["image_attached"] = image_block is not None
    text = json.dumps(result, ensure_ascii=False, indent=2)
    if len(text) > MAX_RESULT_CHARS:
        text = text[:MAX_RESULT_CHARS] + "\n... [resultado truncado; usa 'limit' o filtros mas especificos]"
    blocks = [text]
    if image_block:
        blocks.append(image_block)
    if notices:  # segundo bloque: el resultado principal conserva siempre la misma forma
        blocks.append(_notices_text(notices))
    return blocks


# --------------------------------------------------------------------------
# Protocolo MCP (JSON-RPC sobre stdio)
# --------------------------------------------------------------------------
def send(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False, separators=(",", ":")) + "\n")
    sys.stdout.flush()


def reply(msg_id, result):
    send({"jsonrpc": "2.0", "id": msg_id, "result": result})


def reply_error(msg_id, code, message):
    send({"jsonrpc": "2.0", "id": msg_id, "error": {"code": code, "message": message}})


def handle(msg):
    if not isinstance(msg, dict):
        reply_error(None, -32600, "Invalid Request")
        return
    method = msg.get("method")
    msg_id = msg.get("id")
    is_request = "id" in msg
    if method is None:
        return  # respuesta del cliente a algo nuestro: no enviamos requests, se ignora
    params = msg.get("params") or {}

    if method == "initialize":
        wanted = params.get("protocolVersion")
        version = wanted if wanted in SUPPORTED_PROTOCOLS else SUPPORTED_PROTOCOLS[0]
        reply(msg_id, {
            "protocolVersion": version,
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
            "instructions": (
                "Controla Revit 2025. Las cantidades internas de Revit estan en pies. "
                "Confirma con el usuario antes de modificar o eliminar elementos. "
                "Sobre un proyecto que ya existe en disco, haz primero backup_project (las escrituras lo exigen). "
                "Ruteo: route_pipe (automatico con pendiente), connect_branch (T); rejillas: create_grid; parametros: add_project_parameter; vinculos: list_links, link_revit_file; vistas: duplicate_view, list_view_templates, apply_view_template. Tablas y vistas: list_schedule_fields, create_schedule, get_schedule_data, create_elevation, create_dimension; create_sheet admite title_block. Documentacion: list_types, place_view_on_sheet, create_section, tag_elements, measure_distance, export_quantities_csv. Plomeria: list_pipe_types, list_connectors, create_pipe (con slope_percent o desde el conector de un aparato), connect_pipes; cantidades: get_quantities. Familias: list_families, load_family (.rfa local), place_family_instance. Para REVISAR un modelo: review_model, get_warnings, check_clashes, inspect_element; para contrastar con "
                "planos del usuario: lee sus cifras y usa compare_expected, y mira export_view_image. "
                + ("MODO SOLO LECTURA activo: no se puede modificar nada." if READ_ONLY else "")
            ),
        })
    elif method == "ping":
        reply(msg_id, {})
    elif method == "tools/list":
        reply(msg_id, {"tools": visible_tools()})
    elif method == "tools/call":
        name = params.get("name")
        try:
            blocks = run_tool(name, params.get("arguments") or {})
            reply(msg_id, {"content": [{"type": "text", "text": b} if isinstance(b, str) else b for b in blocks], "isError": False})
        except ToolError as exc:
            reply(msg_id, {"content": [{"type": "text", "text": str(exc)}], "isError": True})
    elif is_request:
        reply_error(msg_id, -32601, "Method not found: %s" % method)
    # notificaciones (notifications/initialized, cancelled, ...) no requieren respuesta


def main():
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8", newline="\n")
    log("listo (v%s)" % SERVER_VERSION)
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            reply_error(None, -32700, "Parse error")
            continue
        try:
            handle(msg)
        except Exception as exc:  # nunca tumbar el proceso por un mensaje
            log("error interno:", repr(exc))
            if isinstance(msg, dict) and "id" in msg:
                reply_error(msg["id"], -32603, "Internal error")


if __name__ == "__main__":
    main()
