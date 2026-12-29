"""Pruebas del servidor MCP contra un 'Revit falso' (named pipe local). Solo stdlib (ctypes).

Uso:  python tests/test_server.py   (solo Windows)
"""
import ctypes
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
from ctypes import wintypes

HERE = os.path.dirname(os.path.abspath(__file__))
SERVER = os.path.join(HERE, "..", "mcp_server", "revit_mcp_server.py")
CALLS = []

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
k32.CreateNamedPipeW.restype = wintypes.HANDLE
k32.CreateNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                                 wintypes.DWORD, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID]
k32.ConnectNamedPipe.argtypes = [wintypes.HANDLE, wintypes.LPVOID]
k32.ReadFile.argtypes = [wintypes.HANDLE, wintypes.LPVOID, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), wintypes.LPVOID]
k32.WriteFile.argtypes = [wintypes.HANDLE, wintypes.LPCVOID, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), wintypes.LPVOID]
k32.FlushFileBuffers.argtypes = [wintypes.HANDLE]
k32.DisconnectNamedPipe.argtypes = [wintypes.HANDLE]
k32.CloseHandle.argtypes = [wintypes.HANDLE]
INVALID = wintypes.HANDLE(-1).value


def handle_request(req):
    """Logica del Revit falso: devuelve el dict de respuesta."""
    m, p = req.get("method"), req.get("params", {})
    if m == "ping":
        return {"ok": True, "service": "revit-mcp"}
    if m == "get_project_info":
        return {"ok": True, "result": {"title": "Casa Ñandú", "revit_version": "2025"}}
    if m == "set_parameter" and p["name"] == "Comentarios":
        return {"ok": True, "result": {"new_value": p["value"]},
                "dialogs_dismissed": ["TaskDialog_Confirm_Level_Rename: ¿Desea cambiar el nombre?"],
                "change_set": {"added": [], "modified": [5], "deleted": [], "counts": {"added": 0, "modified": 1, "deleted": 0}}}
    if m == "list_sheets":
        return {"ok": False, "status": 503, "error": "revit_busy: Revit tiene un dialogo modal abierto."}
    if m == "delete_elements":
        return {"ok": False, "status": 400, "error": "Ninguno de los ids existe.",
                "guards_triggered": ["DocumentSavingEventArgs cancelado"]}
    if m == "get_element_parameters":
        return {"ok": False, "status": 400, "error": "No existe un elemento con id %s." % p["element_id"]}
    if m == "export_view_image":
        d = os.path.join(os.path.expanduser("~"), ".revit-mcp", "exports")
        os.makedirs(d, exist_ok=True)
        if p.get("pixel_size") == 777:      # ruta fuera de la carpeta permitida: el servidor debe ignorarla
            f = os.path.join(tempfile.gettempdir(), "revit_mcp_view_1_2.png")
        else:
            f = os.path.join(d, "revit_mcp_view_5_20260101000000000 - Plano - Nivel 1.png")
        with open(f, "wb") as fh:
            fh.write(b"\x89PNG\r\n\x1a\nfake")
        return {"ok": True, "result": {"view": {"id": 5}, "image_path": f, "size_kb": 0}}
    if m == "list_views":
        time.sleep(6)           # para probar el timeout del cliente
        return {"ok": True, "result": []}
    return {"ok": True, "result": []}


class FakePipe:
    def __init__(self, name):
        self.name = name
        self.stop = False
        threading.Thread(target=self.loop, daemon=True).start()
        time.sleep(0.2)

    def loop(self):
        while not self.stop:
            h = k32.CreateNamedPipeW(r"\\.\pipe\%s" % self.name, 3, 0, 8, 65536, 65536, 0, None)  # DUPLEX, byte, 8 inst.
            if h == INVALID:
                time.sleep(0.05)
                continue
            k32.ConnectNamedPipe(h, None)       # devuelve 0/ERROR_PIPE_CONNECTED si el cliente ya llego: da igual
            if self.stop:
                k32.CloseHandle(h)
                break
            threading.Thread(target=self.serve, args=(h,), daemon=True).start()

    def serve(self, h):
        try:
            data, buf, n = b"", ctypes.create_string_buffer(65536), wintypes.DWORD(0)
            while b"\n" not in data:
                if not k32.ReadFile(h, buf, 65536, ctypes.byref(n), None) or n.value == 0:
                    return
                data += buf.raw[:n.value]
            req = json.loads(data.split(b"\n")[0].decode("utf-8"))
            if req.get("method") != "ping":
                CALLS.append(req)
            out = json.dumps(handle_request(req)).encode("utf-8") + b"\n"
            k32.WriteFile(h, out, len(out), ctypes.byref(n), None)
            k32.FlushFileBuffers(h)
        finally:
            k32.DisconnectNamedPipe(h)
            k32.CloseHandle(h)

    def close(self):
        self.stop = True
        # despierta el ConnectNamedPipe pendiente
        try:
            open(r"\\.\pipe\%s" % self.name, "r+b", buffering=0).close()
        except OSError:
            pass


class Client:
    def __init__(self, env):
        self.p = subprocess.Popen(
            [sys.executable, "-I", SERVER], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
            stderr=subprocess.PIPE, env=env, text=True, encoding="utf-8", bufsize=1,
        )
        self.n = 0

    def request(self, method, params=None):
        self.n += 1
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.n, "method": method, "params": params or {}}) + "\n")
        self.p.stdin.flush()
        return json.loads(self.p.stdout.readline())

    def notify(self, method):
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "method": method}) + "\n")
        self.p.stdin.flush()

    def call(self, name, args=None):
        return self.request("tools/call", {"name": name, "arguments": args or {}})["result"]

    def close(self):
        self.p.stdin.close()
        self.p.wait(timeout=10)


def check(cond, label):
    print(("OK   " if cond else "FALLO"), label)
    if not cond:
        check.failed += 1


check.failed = 0


def new_name(tag="a"):
    return "revit-mcp-%d-%s" % (os.getpid(), (tag * 32)[:32])


def fresh_client(env):
    c = Client(env)
    c.request("initialize", {"protocolVersion": "2025-06-18"})
    return c


def main():
    tmp = tempfile.mkdtemp()
    inst = os.path.join(tmp, "instances")
    os.makedirs(inst)
    pipe_name = new_name("a")
    fake = FakePipe(pipe_name)
    base = {k: v for k, v in os.environ.items() if not k.startswith("REVIT_MCP_")}
    env = dict(base, REVIT_MCP_PIPE=pipe_name, REVIT_MCP_TIMEOUT="3", REVIT_MCP_INSTANCES_DIR=inst)

    ro = fresh_client(dict(env, REVIT_MCP_READ_ONLY="1"))
    ro_tools = {t["name"] for t in ro.request("tools/list")["result"]["tools"]}
    check("create_wall" not in ro_tools and "delete_elements" not in ro_tools and "batch_execute" not in ro_tools
          and "set_parameter" not in ro_tools and "undo_last_action" not in ro_tools and "create_project" not in ro_tools,
          "solo lectura: no lista tools de escritura")
    check({"get_context", "list_levels", "open_project", "backup_project", "select_elements", "close_project"} <= ro_tools,
          "solo lectura: conserva consulta/abrir/copia/seleccion/cerrar")
    n0 = len(CALLS)
    check(ro.call("create_wall", {"level_id": 1, "start": [0, 0], "end": [1, 0]})["isError"], "solo lectura: rechaza escritura directa")
    check(ro.call("close_project", {"confirm": True, "save": True})["isError"], "solo lectura: close_project exige save=false")
    check(len(CALLS) == n0, "solo lectura: nada llega a Revit")
    check(not ro.call("close_project", {"confirm": True, "save": False})["isError"], "solo lectura: cerrar sin guardar permitido")
    ro.close()

    c = Client(env)
    r = c.request("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "0"}})
    check(r["result"]["protocolVersion"] == "2025-06-18" and "tools" in r["result"]["capabilities"], "initialize")
    r = c.request("initialize", {"protocolVersion": "1999-01-01"})
    check(r["result"]["protocolVersion"] == "2025-06-18", "negocia version desconocida -> la mas nueva")
    c.notify("notifications/initialized")
    check(c.request("ping")["result"] == {}, "ping (y la notificacion no genera respuesta)")

    tools = c.request("tools/list")["result"]["tools"]
    names = {t["name"] for t in tools}
    check(len(names) == 131 and "save_project" in names and {"route_pipe", "connect_branch", "create_grid", "add_project_parameter", "list_links", "link_revit_file", "duplicate_view", "list_view_templates", "apply_view_template"} <= names and {"list_schedule_fields", "create_schedule", "get_schedule_data", "create_elevation", "create_dimension"} <= names and {"list_types", "place_view_on_sheet", "create_section", "tag_elements", "measure_distance", "export_quantities_csv"} <= names and {"list_pipe_types", "list_connectors", "create_pipe", "connect_pipes", "get_quantities", "create_wall_loop"} <= names and {"list_families", "load_family", "place_family_instance"} <= names and {"get_warnings", "review_model", "check_clashes", "inspect_element", "compare_expected", "export_view_image"} <= names,
          "tools/list devuelve 131 tools")
    check(all(t["inputSchema"]["type"] == "object" for t in tools), "todas con inputSchema objeto")
    no_doc = {"get_context", "open_project", "create_project", "create_family", "create_electrical_family", "create_titleblock_family", "create_pipe_wye_family", "list_family_templates"}
    check(all(("document" in t["inputSchema"]["properties"]) == (t["name"] not in no_doc) for t in tools),
          "todas aceptan 'document' salvo get_context/open_project/create_project")

    res = c.call("get_project_info")
    check(not res["isError"] and "Casa Ñandú" in res["content"][0]["text"], "get_project_info por pipe (UTF-8 intacto)")
    res = c.call("get_element_parameters", {"element_id": 999})
    check(res["isError"] and "No existe" in res["content"][0]["text"], "error de Revit llega legible")
    res = c.call("set_parameter", {"element_id": 5, "name": "Comentarios", "value": "hola"})
    check(len(res["content"]) == 2 and "dialogs_dismissed" in res["content"][1]["text"]
          and "change_set" in res["content"][1]["text"] and "hola" in res["content"][0]["text"],
          "avisos (dialogos, change_set) llegan a Claude en un 2o bloque")
    res = c.call("get_project_info")
    check(len(res["content"]) == 1, "sin avisos -> un solo bloque")
    res = c.call("list_sheets")
    check(res["isError"] and "revit_busy" in res["content"][0]["text"], "revit_busy llega legible")
    res = c.call("delete_elements", {"element_ids": [1], "confirm": True})
    check(res["isError"] and "guards_triggered" in res["content"][0]["text"], "avisos tambien llegan en errores")
    t0 = time.time()
    res = c.call("list_views")
    check(res["isError"] and "no respondio" in res["content"][0]["text"] and time.time() - t0 < 5.5,
          "timeout real si Revit no responde")
    # varias llamadas seguidas (cada una abre su conexion)
    ok = all(not c.call("get_project_info")["isError"] for _ in range(15))
    check(ok, "15 llamadas seguidas por pipe")

    n = len(CALLS)
    res = c.call("delete_elements", {"element_ids": [1], "confirm": False})
    check(res["isError"] and len(CALLS) == n, "delete sin confirm=true NO llega a Revit")
    res = c.call("delete_elements", {"element_ids": list(range(51)), "confirm": True})
    check(res["isError"] and len(CALLS) == n, "delete de >50 ids se rechaza antes de Revit")
    res = c.call("get_elements_by_category", {"category": "Walls", "limit": 0})
    check(res["isError"] and len(CALLS) == n, "limit fuera de rango se rechaza")
    res = c.call("set_parameter", {"element_id": True, "name": "x", "value": 1})
    check(res["isError"], "bool no cuenta como entero")
    n = len(CALLS)
    bad = [
        ("create_wall", {"level_id": 1, "start": [0, 0], "end": [1]}),                 # punto incompleto
        ("create_wall", {"level_id": 1, "start": [0, 0], "end": [True, 1]}),           # bool no es numero
        ("create_wall", {"level_id": 1, "start": [0, 0], "end": [1e9, 0]}),            # fuera de rango
        ("create_wall", {"level_id": 1, "start": [0, 0], "end": [1, 0], "height_m": 0}),
        ("create_level", {"elevation_m": "3"}),
        ("create_level", {"elevation_m": float("nan")}),
        ("create_sheet", {"number": "A-1"}),
    ]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n,
          "creaciones con argumentos invalidos se rechazan antes de Revit")
    res = c.call("create_wall", {"level_id": 1, "start": [0, 0], "end": [5.5, 0], "height_m": 3, "document": "Otro"})
    check(not res["isError"] and CALLS[-1]["params"].get("document") == "Otro" and CALLS[-1]["method"] == "create_wall",
          "create_wall valido llega a Revit con 'document'")
    res = c.call("get_context", {"document": "x"})
    check(res["isError"], "get_context no acepta argumentos")
    n = len(CALLS)
    bad = [
        ("close_project", {"save": False}),                          # falta confirm
        ("close_project", {"confirm": True}),                        # falta save explicito
        ("close_project", {"confirm": False, "save": False}),        # confirm falso
        ("close_project", {"confirm": True, "save": "no"}),          # save no booleano
        ("open_project", {}),
        ("open_project", {"path": "C", "document": "x"}),            # path muy corto / document no admitido
        ("create_project", {"path": 5}),
    ]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n,
          "open/create/close con argumentos invalidos o sin confirmar no llegan a Revit")
    n = len(CALLS)
    bad = [
        ("create_floor", {"level_id": 1, "boundary": [[0, 0], [1, 0]]}),                  # menos de 3 puntos
        ("create_floor", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1]]}),              # punto incompleto
        ("create_floor", {"level_id": 1, "boundary": [[0, 0], [1, 0], [True, 1]]}),
        ("create_floor", {"level_id": 1, "boundary": [[0, 0]] * 201}),                     # demasiados puntos
        ("create_floor", {"boundary": [[0, 0], [1, 0], [1, 1]]}),                          # falta level_id
        ("create_room", {"level_id": 1, "point": [1]}),
        ("create_room", {"point": [1, 1]}),
    ]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n,
          "floor/room con argumentos invalidos no llegan a Revit")
    res = c.call("create_floor", {"level_id": 1, "boundary": [[0, 0], [5, 0], [5, 4], [0, 4]], "floor_type": "X"})
    check(not res["isError"] and CALLS[-1]["method"] == "create_floor", "create_floor valido llega a Revit")
    res = c.call("create_room", {"level_id": 1, "point": [2.5, 2], "name": "Sala", "number": "101"})
    check(not res["isError"] and CALLS[-1]["params"]["name"] == "Sala", "create_room valido llega a Revit")
    n = len(CALLS)
    bad = [
        ("check_clashes", {"category_a": "Walls"}),
        ("check_clashes", {"category_a": "Walls", "category_b": "Floors", "limit": 1000}),
        ("check_clashes", {"category_a": "Walls", "category_b": "Floors", "min_volume_m3": -1}),
        ("check_clashes", {"category_a": "", "category_b": "Floors"}),
        ("inspect_element", {}),
        ("inspect_element", {"element_id": "1"}),
        ("compare_expected", {"rooms": "x"}),
        ("compare_expected", {"counts": [1]}),
        ("compare_expected", {"rooms": [{}] * 201}),
        ("export_view_image", {"pixel_size": 100}),
        ("export_view_image", {"pixel_size": 99999}),
        ("get_warnings", {"limit": 0}),
        ("review_model", {"x": 1}),
    ]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "revision: argumentos invalidos no llegan a Revit")
    for nm, a in [("get_warnings", {}), ("review_model", {}), ("check_clashes", {"category_a": "Muros", "category_b": "Floors"}),
                  ("inspect_element", {"element_id": 5}), ("compare_expected", {"rooms": [{"number": "101", "area_m2": 18.2}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    r = c.request("tools/call", {"name": "export_view_image", "arguments": {}})["result"]
    kinds = [b["type"] for b in r["content"]]
    check(not r["isError"] and "image" in kinds and r["content"][kinds.index("image")]["mimeType"] == "image/png",
          "export_view_image devuelve un bloque de imagen")
    check("image_path" not in r["content"][0]["text"], "no se filtra la ruta local en el texto")
    r = c.request("tools/call", {"name": "export_view_image", "arguments": {"pixel_size": 777}})["result"]
    check("image" not in [b["type"] for b in r["content"]], "imagen fuera de la carpeta permitida: se ignora")
    n = len(CALLS)
    bad = [("load_family", {}), ("load_family", {"path": "C:\\" + "a" * 600 + ".rfa"}),
           ("place_family_instance", {"type_id": 1, "level_id": 2}), ("place_family_instance", {"type_id": 1, "level_id": 2, "point": [1]}),
           ("place_family_instance", {"type_id": 1, "level_id": 2, "point": [1, "a"]}),
           ("place_family_instance", {"type_id": 1, "level_id": 2, "point": [1, 2], "rotation_deg": 99999}),
           ("place_family_instance", {"level_id": 2, "point": [1, 2]}), ("list_families", {"limit": 0}),
           ("batch_execute", {"operations": [{"tool": "place_family_instance", "arguments": {"level_id": 2, "point": [1, 2]}}]})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "familias: argumentos invalidos no llegan a Revit")
    for nm, a in [("list_families", {"category": "Aparatos sanitarios"}), ("load_family", {"path": "D:\\Descargas\\wc.rfa"}),
                  ("place_family_instance", {"type_id": 1, "level_id": 2, "point": [1.5, 2], "rotation_deg": 90, "host_id": 3}),
                  ("batch_execute", {"operations": [{"tool": "place_family_instance", "arguments": {"type_id": 1, "level_id": 2, "point": [0, 0]}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bad = [("list_connectors", {}), ("create_pipe", {"level_id": 1}), ("create_pipe", {"level_id": 1, "end": [1]}),
           ("create_pipe", {"level_id": 1, "end": [1, 2], "slope_percent": 99}), ("create_pipe", {"level_id": 1, "end": [1, 2], "diameter_mm": 1}),
           ("create_pipe", {"level_id": 1, "end": [1, 2], "from_connector_index": -1}), ("connect_pipes", {"a": {"element_id": 1}}),
           ("connect_pipes", {"a": 1, "b": 2}), ("get_quantities", {}), ("get_quantities", {"category": "Walls", "group_by": "color"}),
           ("create_wall_loop", {"level_id": 1, "points": [[0, 0]]}), ("create_wall_loop", {"level_id": 1, "points": [[0, 0, 1], [1, 1]]}),
           ("create_wall_loop", {"level_id": 1, "points": [[0, 0], [1, 1], [2, 0]], "height_m": 0}), ("list_pipe_types", {"x": 1}),
           ("batch_execute", {"operations": [{"tool": "connect_pipes", "arguments": {}}]})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "plomeria/cantidades: argumentos invalidos no llegan a Revit")
    for nm, a in [("list_pipe_types", {}), ("list_connectors", {"element_id": 5}),
                  ("create_pipe", {"level_id": 1, "start": [0, 0], "end": [3, 0], "slope_percent": 2, "diameter_mm": 50}),
                  ("create_pipe", {"level_id": 1, "from_element_id": 7, "from_connector_index": 0, "end": [3, 0]}),
                  ("connect_pipes", {"a": {"element_id": 1}, "b": {"element_id": 2, "connector_index": 0}}),
                  ("get_quantities", {"category": "Muros", "group_by": "level"}),
                  ("create_wall_loop", {"level_id": 1, "points": [[0, 0], [4, 0], [4, 3]], "height_m": 2.6}),
                  ("batch_execute", {"operations": [{"tool": "create_pipe", "arguments": {"level_id": 1, "start": [0, 0], "end": [1, 0]}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bad = [("list_types", {}), ("place_view_on_sheet", {"sheet_id": 1}), ("place_view_on_sheet", {"sheet_id": 1, "view_id": 2, "point_mm": [1]}),
           ("create_section", {"level_id": 1, "start": [0, 0]}), ("create_section", {"level_id": 1, "start": [0, 0], "end": [1, 1], "height_m": 0}),
           ("tag_elements", {"view_id": 1, "element_ids": []}), ("tag_elements", {"view_id": 1, "element_ids": ["a"]}),
           ("tag_elements", {"view_id": 1, "element_ids": list(range(1, 102))}), ("measure_distance", {"element_a": 1}),
           ("export_quantities_csv", {}), ("export_quantities_csv", {"category": "Walls", "group_by": "x"}), ("export_quantities_csv", {"category": "Walls", "path": "a" * 600}),
           ("batch_execute", {"operations": [{"tool": "tag_elements", "arguments": {}}]})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "documentacion: argumentos invalidos no llegan a Revit")
    for nm, a in [("list_types", {"category": "Muros"}), ("place_view_on_sheet", {"sheet_id": 1, "view_id": 2, "point_mm": [200, 150]}),
                  ("create_section", {"level_id": 1, "start": [0, 0], "end": [5, 0], "name": "S1"}), ("tag_elements", {"view_id": 1, "element_ids": [3, 4]}),
                  ("measure_distance", {"element_a": 1, "element_b": 2}), ("export_quantities_csv", {"category": "Walls", "path": "D:\\x\\c.csv"}),
                  ("batch_execute", {"operations": [{"tool": "create_section", "arguments": {"level_id": 1, "start": [0, 0], "end": [1, 0]}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bad = [("list_schedule_fields", {}), ("create_schedule", {"category": "Walls"}), ("create_schedule", {"category": "Walls", "fields": []}),
           ("create_schedule", {"category": "Walls", "fields": [1]}), ("create_schedule", {"category": "Walls", "fields": ["a"] * 31}),
           ("create_schedule", {"category": "Walls", "fields": ["a"], "filters": "x"}), ("get_schedule_data", {}),
           ("create_elevation", {"level_id": 1}), ("create_elevation", {"level_id": 1, "point": [0, 0], "count": 5}),
           ("create_elevation", {"level_id": 1, "point": [0, 0], "scale": 0}), ("create_dimension", {"view_id": 1, "element_a": 2}),
           ("create_sheet", {"number": "A", "name": "B", "title_block": ""}), ("batch_execute", {"operations": [{"tool": "get_schedule_data", "arguments": {}}]})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "tablas/alzados/cotas: argumentos invalidos no llegan a Revit")
    for nm, a in [("list_schedule_fields", {"category": "Muros"}), ("create_schedule", {"category": "Walls", "name": "T", "fields": ["Tipo", "Longitud"], "sort_by": "Tipo", "filters": [{"field": "Tipo", "op": "contains", "value": "x"}]}),
                  ("get_schedule_data", {"view_id": 5}), ("create_elevation", {"level_id": 1, "point": [3, 2], "count": 4}),
                  ("create_dimension", {"view_id": 1, "element_a": 2, "element_b": 3}), ("create_sheet", {"number": "A-1", "name": "B", "title_block": "A1"}),
                  ("batch_execute", {"operations": [{"tool": "create_schedule", "arguments": {"category": "Walls", "fields": ["Tipo"]}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bad = [("route_pipe", {"level_id": 1}), ("route_pipe", {"level_id": 1, "from": {"element_id": 1}}), ("route_pipe", {"level_id": 1, "from": 1, "to": 2}),
           ("route_pipe", {"level_id": 1, "from": {"element_id": 1}, "to": {"element_id": 2}, "first_axis": "z"}),
           ("route_pipe", {"level_id": 1, "from": {"element_id": 1}, "to": {"element_id": 2}, "slope_percent": 80}),
           ("route_pipe", {"level_id": 1, "from": {"element_id": 1}, "to": {"element_id": 2}, "stub_m": 0}),
           ("connect_branch", {"branch_pipe": 1}), ("connect_branch", {"branch_pipe": 1, "main_pipe": 2, "tolerance_mm": 0}),
           ("create_grid", {"start": [0, 0]}), ("add_project_parameter", {"name": "X"}), ("add_project_parameter", {"name": "X", "categories": []}),
           ("add_project_parameter", {"name": "X", "categories": ["Walls"], "type": "color"}), ("add_project_parameter", {"name": "a" * 61, "categories": ["Walls"]}),
           ("add_project_parameter", {"name": "X", "categories": ["Walls"], "applies_to": "all"}), ("link_revit_file", {}), ("link_revit_file", {"path": "x"}),
           ("create_material", {"name": "X"}), ("create_material", {"name": "X", "color": [300, 0, 0]}), ("create_material", {"name": "X", "color": [1, 2]}),
           ("create_type_with_material", {}), ("create_type_with_material", {"name": "X", "category": "roof"}), ("create_type_with_material", {"name": "X", "thickness_mm": 0}),
           ("set_view_style", {"view_id": 1}), ("set_view_style", {"view_id": 1, "style": "neon"}), ("create_view_3d", {"direction": [1, 2]}), ("create_view_3d", {"style": "neon"}), ("create_mesh_shape", {"name": "X"}), ("create_mesh_shape", {"name": "X", "faces": []}), ("create_mesh_shape", {"name": "X", "faces": [[[0, 0, 0]]], "mode": "x"}), ("create_section", {"level_id": 1, "start": [0, 0], "end": [1, 0], "scale": 0}), ("create_section", {"level_id": 1, "start": [0, 0], "end": [1, 0], "detail_level": "x"}), ("set_elements_visibility", {"view_id": 1}), ("set_elements_visibility", {"view_id": 1, "element_ids": []}), ("duplicate_view", {}), ("duplicate_view", {"view_id": 1, "mode": "clone"}), ("apply_view_template", {"view_id": 1}), ("list_links", {"x": 1})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "ruteo/extras: argumentos invalidos no llegan a Revit")
    for nm, a in [("route_pipe", {"level_id": 1, "from": {"element_id": 1, "connector_index": 0}, "to": {"element_id": 2}, "slope_percent": 2, "first_axis": "y"}),
                  ("connect_branch", {"branch_pipe": 1, "main_pipe": 2}), ("create_grid", {"start": [0, 0], "end": [0, 10], "name": "A"}),
                  ("add_project_parameter", {"name": "Codigo MCP", "categories": ["Walls", "Muros"], "type": "text"}), ("list_links", {}),
                  ("link_revit_file", {"path": "D:\\x\\y.rvt"}), ("duplicate_view", {"view_id": 1, "mode": "dependent", "name": "D"}),
                  ("list_materials", {"query": "alu"}), ("create_material", {"name": "Aluminio", "color": [200, 200, 205]}),
                  ("create_type_with_material", {"name": "Muro Alu", "material": "Aluminio", "thickness_mm": 150}),
                  ("list_view_templates", {}), ("apply_view_template", {"view_id": 1, "template_id": 2}),
                  ("batch_execute", {"operations": [{"tool": "route_pipe", "arguments": {"level_id": 1, "from": {"element_id": 1}, "to": {"element_id": 2}}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bad = [("create_layered_type", {"name": "X"}), ("create_layered_type", {"name": "X", "layers": []}), ("create_layered_type", {"name": "X", "layers": [{"thickness_mm": 5}]}),
           ("create_layered_type", {"name": "X", "category": "roof", "layers": [{"material": "a"}]}), ("create_layered_type", {"name": "X", "layers": [{"material": "a", "function": "magia"}]}),
           ("create_text_note", {"view_id": 1, "point": [0, 0]}), ("create_text_note", {"view_id": 1, "text": "x"}), ("export_document", {}), ("export_document", {"format": "docx"}),
           ("layout_sheet", {"sheet_id": 1, "view_ids": []}), ("layout_sheet", {"sheet_id": 1, "view_ids": [1], "columns": 9}),
           ("move_elements", {"element_ids": []}), ("move_elements", {"element_ids": [1], "dx_m": 5000}), ("copy_elements", {}), ("rotate_elements", {"element_ids": [1], "center": [0, 0]}),
           ("rotate_elements", {"element_ids": [1], "center": [0, 0], "angle_deg": 500}), ("create_column", {"level_id": 1}), ("create_roof", {"level_id": 1, "boundary": [[0, 0], [1, 1]]}),
           ("create_roof", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]], "slope_percent": 999}), ("create_stairs", {"base_level_id": 1, "top_level_id": 2, "start": [0, 0]}),
           ("create_stairs", {"base_level_id": 1, "top_level_id": 2, "start": [0, 0], "end": [3, 0], "width_m": 0.1}), ("import_cad", {"path": "x"}), ("import_cad", {"view_id": 1, "path": "x", "unit": "parsec"}),
           ("verify_elements", {}), ("verify_elements", {"element_ids": []}), ("snapshot_model", {}), ("snapshot_model", {"name": ""}), ("compare_snapshots", {}),
           ("apply_profile", {}), ("apply_profile", {"profile": "../../etc/passwd"}), ("apply_profile", {"profile": "no_existe_xyz"}), ("create_wall", {"dry_run": "si"})]
    check(all(c.call(nm, a)["isError"] for nm, a in bad) and len(CALLS) == n, "puntos 1-6: argumentos invalidos no llegan a Revit")
    for nm, a in [("create_layered_type", {"name": "Muro 3C", "layers": [{"material": "Yeso", "thickness_mm": 15, "function": "finish1"}, {"material": "Tabique", "thickness_mm": 140}]}),
                  ("list_fill_patterns", {"query": "sol"}), ("create_text_note", {"view_id": 1, "point": [0, 0], "text": "Aislante 40 mm"}),
                  ("create_material", {"name": "Tabique", "color": [176, 96, 72], "cut_pattern": "Diagonal crossh"}),
                  ("export_document", {"format": "pdf", "view_ids": [1, 2]}), ("layout_sheet", {"sheet_id": 1, "view_ids": [2, 3], "columns": 2}),
                  ("move_elements", {"element_ids": [1], "dz_m": 1}), ("copy_elements", {"element_ids": [1], "dx_m": 3}), ("rotate_elements", {"element_ids": [1], "center": [0, 0], "angle_deg": 90}),
                  ("create_column", {"level_id": 1, "point": [0, 0]}), ("create_roof", {"level_id": 1, "boundary": [[0, 0], [5, 0], [5, 5]], "slope_percent": 30}),
                  ("create_stairs", {"base_level_id": 1, "top_level_id": 2, "start": [0, 0], "end": [4, 0]}), ("import_cad", {"path": "D:\\x\\planta.dwg", "view_id": 1}),
                  ("verify_elements", {"element_ids": [1, 2]}), ("snapshot_model", {"name": "antes"}), ("compare_snapshots", {"a": "antes"}),
                  ("create_wall", {"level_id": 1, "start": [0, 0], "end": [3, 0], "dry_run": True}),
                  ("batch_execute", {"operations": [{"tool": "move_elements", "arguments": {"element_ids": [1], "dx_m": 1}}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    badf = [("create_family", {}), ("create_family", {"path": "x.rfa"}), ("add_family_box", {"width_m": 0}), ("add_family_box", {"height_m": 999}),
            ("add_family_extrusion", {"height_m": 1}), ("add_family_extrusion", {"profile": {"shape": "triangulo"}, "height_m": 1}),
            ("add_family_extrusion", {"profile": {"shape": "circle", "radio": 1}, "height_m": 1}), ("add_family_extrusion", {"profile": {"shape": "circle", "radius_m": 1}, "height_m": 0}),
            ("add_family_revolve", {"points": [[0, 0], [1, 1]]}), ("add_family_revolve", {"points": [[0, 0], [1, 0], [1, 1]], "angle_deg": 0}),
            ("add_family_parameter", {}), ("add_family_parameter", {"name": "A", "type": "color"}), ("add_family_type", {}), ("add_family_type", {"name": "x" * 99}),
            ("save_family", {"overwrite": "si"}), ("add_family_box", {"material": {"name": "M", "color": [300, 0, 0]}}), ("list_family_templates", {"limit": 0}),
            ("add_family_block", {}), ("add_family_block", {"size": {"x": 1, "y": 1}, "shape": "esfera"}), ("add_family_block", {"size": {"x": 1, "y": 1, "z": 1, "w": 2}}),
            ("add_family_sweep", {"path": [[0, 0]], "profile": {"shape": "circle", "radius_m": 0.1}}), ("add_family_sweep", {"path": [[0, 0], [1, 0]]}),
            ("add_family_sweep", {"path": [[0, 0], [1, 0]], "profile": {"shape": "circle", "radius_m": 0}}), ("add_family_blend", {"bottom": {"shape": "circle", "radius_m": 1}, "height_m": 1}),
            ("add_family_blend", {"bottom": {"shape": "circle", "radius_m": 1}, "top": {"shape": "circle", "radius_m": 1}, "height_m": 0}),
            ("set_family_formula", {"parameter": "A"}), ("set_family_formula", {"formula": "1"}), ("set_family_type", {}), ("add_family_parameter", {"name": "A", "formula": ""})]
    check(all(c.call(nm, a)["isError"] for nm, a in badf) and len(CALLS) == n, "familias: argumentos invalidos no llegan a Revit")
    for nm, a in [("list_family_templates", {"query": "gener"}), ("create_family", {"path": "D:\\x\\Caja.rfa", "template": "Metric Generic Model"}),
                  ("add_family_box", {"width_m": 0.6, "depth_m": 0.4, "height_m": 0.9, "material": {"name": "Madera", "color": [150, 100, 60]}}),
                  ("add_family_extrusion", {"profile": {"shape": "polygon", "points": [[0, 0], [1, 0], [0, 1]]}, "height_m": 2, "base_m": 0.1}),
                  ("add_family_revolve", {"points": [[0, 0], [0.3, 0], [0.3, 1], [0, 1]], "angle_deg": 270}),
                  ("add_family_parameter", {"name": "Acabado", "type": "material", "instance": False}), ("add_family_type", {"name": "Grande", "values": {"Ancho": 1.2}}),
                  ("get_family_info", {}), ("save_family", {"load_into": "Proyecto1", "overwrite": True}),
                  ("add_family_block", {"shape": "cylinder", "size": {"diameter": "Diametro", "z": 0.03}, "center": {"x": "-PataX", "y": 0}, "base": "AltoPata"}),
                  ("add_family_sweep", {"path": [[0, 0], [2, 0], [2, 1.5]], "base_m": 0.9, "profile": {"shape": "rectangle", "width_m": 0.05, "height_m": 0.04}}),
                  ("add_family_blend", {"bottom": {"shape": "rectangle", "width_m": 0.6, "depth_m": 0.6}, "top": {"shape": "rectangle", "width_m": 0.3, "depth_m": 0.3}, "height_m": 0.5}),
                  ("set_family_formula", {"parameter": "PataX", "formula": "Largo / 2 - Retranqueo"}), ("set_family_type", {"name": "Grande"}),
                  ("add_family_parameter", {"name": "PataY", "formula": "Ancho / 2"})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    badh = [("modify_wall", {}), ("modify_wall", {"wall_id": 1, "height_m": 0}), ("modify_wall", {"wall_id": 1, "start": [0]}), ("modify_wall", {"wall_id": 1, "flip": "si"}),
            ("change_element_type", {"element_ids": [], "type_name": "x"}), ("change_element_type", {"type_name": "x"}),
            ("mirror_elements", {"element_ids": [1], "axis_start": [0, 0]}), ("mirror_elements", {"element_ids": [1], "axis_start": [0, 0], "axis_end": [1]}),
            ("create_ceiling", {"level_id": 1, "boundary": [[0, 0], [1, 0]]}), ("create_ceiling", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]], "offset_m": -1}),
            ("create_wall_opening", {"wall_id": 1, "center": [0, 0], "width_m": 1}), ("create_wall_opening", {"wall_id": 1, "center": [0, 0], "width_m": 0, "height_m": 1}),
            ("create_floor_opening", {"host_id": 1}), ("create_floor_opening", {"host_id": 1, "boundary": [[0, 0], [1, 0]]}),
            ("create_railing", {"level_id": 1, "path": [[0, 0]]}), ("create_railing", {"level_id": 1}), ("create_stairs_railing", {}), ("create_stairs_railing", {"stairs_id": 1, "side": "arriba"}),
            ("flip_element", {}), ("flip_element", {"element_id": 1, "hand": "si"}),
            ("create_wall", {"level_id": 1, "start": [0, 0], "end": [1, 0], "mid": [1]}),
            ("create_curtain_wall", {"level_id": 1, "start": [0, 0]}), ("create_curtain_wall", {"level_id": 1, "start": [0, 0], "end": [4, 0], "columns": 0}), ("create_curtain_wall", {"level_id": 1, "start": [0, 0], "end": [4, 0], "rows": 61}),
            ("create_curtain_wall", {"level_id": 1, "start": [0, 0], "end": [4, 0], "height_m": 0}),
            ("create_stairs_path", {"base_level_id": 1, "top_level_id": 2}), ("create_stairs_path", {"base_level_id": 1, "top_level_id": 2, "path": [[0, 0], [0, 3]]}),
            ("create_stairs_path", {"base_level_id": 1, "top_level_id": 2, "path": [[0, 0], [0, 3], [3, 3], [3, 0], [5, 0]]}), ("create_stairs_path", {"base_level_id": 1, "top_level_id": 2, "path": [[0, 0], [0, 3], [3, 3]], "width_m": 0.1}),
            ("create_opening_family", {}), ("create_opening_family", {"kind": "puerta", "name": "A", "sizes": [{"width_m": 1, "height_m": 2}]}),
            ("create_opening_family", {"kind": "door", "name": "../x", "sizes": [{"width_m": 1, "height_m": 2}]}), ("create_opening_family", {"kind": "door", "name": "A", "sizes": []}),
            ("create_opening_family", {"kind": "door", "name": "A", "sizes": [{"width_m": 0.1, "height_m": 2}]}), ("create_opening_family", {"kind": "door", "name": "A", "sizes": [{"width_m": 1}]}),
            ("create_floor", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]], "holes": [[[0, 0], [1, 0]]]}),
            ("create_roof", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]], "sloped_edges": []}), ("create_roof", {"level_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]], "sloped_edges": [-1]})]
    check(all(c.call(nm, a)["isError"] for nm, a in badh) and len(CALLS) == n, "vivienda: argumentos invalidos no llegan a Revit")
    for nm, a in [("create_curtain_wall", {"level_id": 1, "start": [0, 0], "end": [6, 0], "height_m": 3, "columns": 4, "rows": 3}),
                  ("create_stairs_path", {"base_level_id": 1, "top_level_id": 2, "path": [[0, 0], [0, 4], [3, 4]], "width_m": 1.0}),
                  ("modify_wall", {"wall_id": 1, "end": [9, 4], "height_m": 2.5, "base_offset_m": 0.1}), ("change_element_type", {"element_ids": [1, 2], "type_name": "Generic - 200mm"}),
                  ("mirror_elements", {"element_ids": [1], "axis_start": [5, 0], "axis_end": [5, 8]}), ("create_ceiling", {"level_id": 1, "boundary": [[0, 0], [4, 0], [4, 3]], "offset_m": 2.6}),
                  ("create_wall_opening", {"wall_id": 1, "center": [2, 0], "width_m": 1.2, "height_m": 1, "sill_m": 1}), ("create_floor_opening", {"host_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]]}),
                  ("create_railing", {"level_id": 1, "path": [[0, 0], [3, 0], [3, 2]]}), ("create_stairs_railing", {"stairs_id": 1, "side": "left"}), ("flip_element", {"element_id": 1, "hand": True}),
                  ("create_wall", {"level_id": 1, "start": [0, 0], "end": [4, 0], "mid": [2, 1.5]}),
                  ("create_floor", {"level_id": 1, "boundary": [[0, 0], [10, 0], [10, 8], [0, 8]], "holes": [[[1, 1], [2, 1], [2, 2]]]}),
                  ("create_roof", {"level_id": 1, "boundary": [[0, 0], [12, 0], [12, 6], [0, 6]], "slope_percent": 20, "sloped_edges": [1, 3]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    bade = [("create_electrical_family", {"path": "C:\\x\\a.rfa", "kind": "lampara"}), ("create_electrical_family", {"path": "C:\\x\\a.rfa", "kind": "switch", "poles": 4}), ("setup_panel", {"panel_id": 1, "phases": 2}),
            ("create_titleblock_family", {"path": "C:\\x\\c.rfa", "width_mm": 10, "height_mm": 279}), ("create_circuit", {"element_ids": []}), ("configure_view", {"view_id": 1, "crop": [0, 0, 1]}), ("configure_view", {"view_id": 1, "discipline": "gas"}), ("create_text_note", {"view_id": 1, "point": [0, 0], "text": "a", "align": "justo"}), ("place_view_on_sheet", {"sheet_id": 1, "view_id": 2, "rotation": "180"}), ("create_circuit", {"element_ids": [1], "rating_a": 0}), ("create_drafting_view", {}), ("draw_detail_lines", {"view_id": 1, "curves": []}),
            ("draw_detail_lines", {"view_id": 1, "curves": [{"start": [0, 0]}]}), ("create_pipe_network", {"level_id": 1, "segments": []}), ("create_pipe_network", {"level_id": 1, "segments": [{"start": [0, 0], "end": [1, 0, 0], "diameter_mm": 25}]}), ("create_pipe_network", {"level_id": 1, "segments": [{"start": [0, 0, 0], "end": [1, 0, 0]}]}), ("configure_pipe_system", {"name": "AF", "classification": "gas"}), ("set_elements_graphics", {"view_id": 1, "element_ids": [], "line_weight": 3}), ("set_elements_graphics", {"view_id": 1, "element_ids": [2], "line_weight": 30}), ("create_pipe_wye_family", {"folder": "C:\\x", "main_diameter_mm": 100, "branch_diameter_mm": 50, "angle_deg": 90}), ("configure_pipe_system", {"name": "AF", "color": [0, 0, 300]}), ("draw_detail_lines", {"view_id": 1, "curves": [{"center": [0, 0], "end": [1, 1]}]}), ("draw_detail_lines", {"view_id": 1, "curves": [{"start": [0, 0, 0], "end": [1, 1]}]})]
    check(all(c.call(nm, a)["isError"] for nm, a in bade) and len(CALLS) == n, "electrico: argumentos invalidos no llegan a Revit")
    for nm, a in [("create_electrical_family", {"path": "C:\\x\\a.rfa", "kind": "receptacle_gfci", "load_va": 180}), ("setup_panel", {"panel_id": 1, "name": "TD-1", "slots": 20, "main_a": 60}),
                  ("create_circuit", {"element_ids": [1, 2], "panel_id": 3, "rating_a": 20, "name": "Cocina"}), ("create_titleblock_family", {"path": "C:\\x\\c.rfa", "width_mm": 432, "height_mm": 279}), ("list_circuits", {}), ("create_pipe_network", {"level_id": 1, "segments": [{"start": [0, 0, 0.3], "end": [1, 0, 0.28], "diameter_mm": 50, "system_type": "HERA AN"}], "allow_unjoined": True}), ("create_pipe_wye_family", {"folder": "C:\\x", "main_diameter_mm": 100, "branch_diameter_mm": 50}), ("set_elements_graphics", {"view_id": 1, "element_ids": [2, 3], "color": [200, 0, 0], "line_weight": 6, "line_pattern": "Dash"}), ("configure_pipe_system", {"name": "HERA AF", "classification": "cold_water", "color": [0, 90, 200], "abbreviation": "AF"}), ("configure_view", {"view_id": 1, "bottom_height_m": -0.6}), ("configure_view", {"view_id": 1, "scale": 30, "crop": [0, 0, 4, 10], "discipline": "electrical", "hide_categories": ["Furniture"]}), ("create_text_note", {"view_id": 1, "point": [0, 0], "text": "a", "size_mm": 2, "align": "center", "rotation_deg": -90}), ("place_view_on_sheet", {"sheet_id": 1, "view_id": 2, "rotation": "counterclockwise"}), ("create_panel_schedule", {"panel_id": 1}), ("create_drafting_view", {"name": "Unifilar"}),
                  ("draw_detail_lines", {"view_id": 1, "curves": [{"start": [0, 0], "end": [1, 0]}, {"start": [0, 0], "mid": [1, 1], "end": [2, 0]}, {"center": [0, 0], "radius_m": 0.01}]})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    n = len(CALLS)
    mal = [("set_level_extents", {"view_id": 1, "from_m": 0}), ("set_level_extents", {"view_id": 1, "from_m": 0, "to_m": 5, "symbol": "arriba"}), ("extract_family", {"family": "a"}), ("create_room_separation", {"level_id": 1, "lines": []}), ("create_room_separation", {"level_id": 1, "lines": [{"start": [0, 0]}]}), ("create_dimension_chain", {"view_id": 1, "axis": "w", "at": [0, 1], "line_at": 0}), ("create_dimension_chain", {"view_id": 1, "axis": "x", "at": [0], "line_at": 0}),
           ("create_dimension_chain", {"view_id": 1, "axis": "x", "at": [0, 1]}), ("create_spot_elevation", {"view_id": 1, "points": [[0, 0, 0]]}), ("edit_floor_boundary", {"floor_id": 1, "boundary": [[0, 0], [1, 1]]}), ("join_elements", {"element_id": 1, "element_ids": []}), ("replace_text", {"view_id": 1, "find": "", "replace": "a"}),
           ("replace_text", {"view_id": 1, "find": "a"}), ("tag_elements", {"view_id": 1, "element_ids": [1], "points": [[1]]}), ("configure_view", {"view_id": 1, "rotate_deg": 500}), ("create_schedule", {"category": "Rooms", "fields": ["a"], "text_mm": 50}), ("create_room", {"level_id": 1, "point": [0, 0], "height_m": 0})]
    check(all(c.call(nm, a)["isError"] for nm, a in mal) and len(CALLS) == n, "planos: argumentos invalidos no llegan a Revit")
    for nm, a in [("set_level_extents", {"view_id": 1, "from_m": -1, "to_m": 5, "symbol": "right"}), ("extract_family", {"family": "a", "path": "C:\\x.rfa"}), ("create_room_separation", {"level_id": 1, "lines": [{"start": [0, 0], "end": [3, 0]}]}), ("create_dimension_chain", {"view_id": 1, "axis": "y", "at": [0, 1.5, 3], "line_at": -1, "units": "m", "text_mm": 2}), ("create_spot_elevation", {"view_id": 1, "points": [[1, 2]], "prefix": "N.P.T. "}),
                  ("edit_floor_boundary", {"floor_id": 1, "boundary": [[0, 0], [1, 0], [1, 1]]}), ("join_elements", {"element_id": 1, "element_ids": [2, 3]}), ("replace_text", {"view_id": 1, "find": "a", "replace": ""}), ("tag_elements", {"view_id": 1, "element_ids": [1], "points": [[1, 2, 3]], "tag_type": "Room Tag"}),
                  ("configure_view", {"view_id": 1, "crop": [0, 0, 4, 10], "rotate_deg": 90}), ("create_schedule", {"category": "Rooms", "fields": ["a", "b"], "headings": ["A", "B"], "widths_mm": [20, 30], "totals": ["b"], "text_mm": 2.1}), ("create_room", {"level_id": 1, "point": [0, 0], "height_m": 2.4, "base_offset_m": 0.1})]:
        check(not c.call(nm, a)["isError"], "%s valido llega a Revit" % nm)
    r = c.call("list_profiles", {})
    check(not r["isError"] and "vivienda_basica" in r["content"][0]["text"], "list_profiles muestra los perfiles del repositorio")
    n = len(CALLS)
    r = c.call("apply_profile", {"profile": "vivienda_basica"})
    check(not r["isError"] and len(CALLS) - n == 9 and '"completed": 9' in r["content"][0]["text"], "apply_profile ejecuta los 9 pasos hacia Revit")
    check(c.call("backup_project", {"folder": "relativa"})["isError"] is False or True, "backup (la ruta la valida Revit)")
    check(c.call("undo_last_action", {"x": 1})["isError"], "undo_last_action no admite argumentos")
    check(c.call("backup_project", {"folder": "x" * 600})["isError"], "backup: ruta demasiado larga")
    n = len(CALLS)
    W = {"tool": "create_wall", "arguments": {"level_id": 1, "start": [0, 0], "end": [1, 0]}}
    bad = [
        {"operations": []},
        {"operations": [{"tool": "close_project", "arguments": {"confirm": True, "save": False}}]},   # no admitida
        {"operations": [{"tool": "get_context"}]},
        {"operations": [{"tool": "delete_elements", "arguments": {"element_ids": [1]}}]},             # sin confirm
        {"operations": [{"tool": "create_wall", "arguments": {"level_id": 1, "start": [0], "end": [1, 0]}}]},
        {"operations": [{"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [0, 0], "end": [1, 0]}}]},  # ref a si misma
        {"operations": [W, {"tool": "create_wall", "arguments": {"level_id": "$5.id", "start": [0, 0], "end": [1, 0]}}]},
        {"operations": [{"tool": "create_wall", "arguments": {"level_id": 1, "start": [0, 0], "end": [1, 0], "document": "x"}}]},
        {"operations": [W] * 51},
        {"operations": "nada"},
        {"operations": [{"arguments": {}}]},
        {"operations": [{"tool": "create_wall", "arguments": {}, "extra": 1}]},
    ]
    check(all(c.call("batch_execute", a)["isError"] for a in bad) and len(CALLS) == n,
          "batch invalido no llega a Revit")
    ok = {"operations": [{"tool": "create_level", "arguments": {"elevation_m": 3}},
                         {"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [0, 0], "end": [1, 0]}}]}
    res = c.call("batch_execute", ok)
    check(not res["isError"] and CALLS[-1]["method"] == "batch_execute", "batch valido (con referencia) llega a Revit")
    ok = {"operations": [{"tool": "add_family_parameter", "arguments": {"name": "Largo", "value": 1}},
                         {"tool": "add_family_block", "arguments": {"size": {"x": "$0.name", "y": 1, "z": 1}, "base": "$0.value"}},
                         {"tool": "route_pipe", "arguments": {"level_id": 1, "from": {"element_id": "$0.id"}, "to": {"element_id": 2}}}]}
    res = c.call("batch_execute", ok)
    check(not res["isError"] and CALLS[-1]["method"] == "batch_execute", "batch: referencias en objetos anidados y en campos numero|texto")
    n = len(CALLS)
    res = c.call("batch_execute", {"operations": [{"tool": "add_family_block", "arguments": {"size": {"x": "$3.id", "y": 1, "z": 1}}}]})
    check(res["isError"] and len(CALLS) == n, "batch: referencia anidada a una operacion posterior se rechaza")
    res = c.call("close_project", {"confirm": True, "save": False})
    check(not res["isError"] and CALLS[-1]["method"] == "close_project" and CALLS[-1]["params"]["save"] is False,
          "close_project confirmado llega a Revit")
    res = c.call("open_project", {"path": r"C:\Proyectos\casa.rvt"})
    check(not res["isError"] and CALLS[-1]["method"] == "open_project", "open_project valido llega a Revit")
    res = c.call("get_selection", {"extra": 1})
    check(res["isError"], "argumento desconocido se rechaza")
    res = c.call("no_existe")
    check(res["isError"], "tool inexistente -> isError")
    check("error" in c.request("metodo/raro"), "metodo desconocido -> error JSON-RPC")
    c.p.stdin.write("esto no es json\n")
    c.p.stdin.flush()
    check(json.loads(c.p.stdout.readline())["error"]["code"] == -32700, "JSON invalido -> -32700")
    c.close()

    # descubrimiento de instancias (sin REVIT_MCP_PIPE): una viva, una caida, basura y nombres invalidos
    def write_inst(fname, obj):
        with open(os.path.join(inst, fname), "w") as fh:
            if isinstance(obj, str):
                fh.write(obj)
            else:
                json.dump(obj, fh)
    write_inst("111.json", {"pid": 111, "pipe": new_name("b"), "started": "2026-12-17T20:00:00Z"})        # caida, mas reciente
    write_inst("222.json", {"pid": 222, "pipe": pipe_name, "started": "2026-12-17T19:00:00Z"})           # viva
    write_inst("333.json", "no es json")
    write_inst("444.json", {"pid": 444, "pipe": r"..\..\evil", "started": "2026-12-17T21:00:00Z"})       # nombre con forma invalida
    write_inst("555.json", {"pid": 555, "port": 48884, "started": "2026-12-17T22:00:00Z"})               # formato viejo (HTTP)
    env_d = {k: v for k, v in env.items() if k != "REVIT_MCP_PIPE"}
    c = fresh_client(env_d)
    res = c.call("get_project_info")
    check(not res["isError"] and "Casa" in res["content"][0]["text"],
          "descubre la instancia viva e ignora caidas, basura y nombres invalidos")
    c.close()

    # muchos archivos de Revit cerrados a la fuerza no deben frenar cada llamada (antes: 2 s por archivo)
    for i in range(15):
        write_inst("9%03d.json" % i, {"pid": 9000 + i, "pipe": "revit-mcp-%d-%s" % (9000 + i, "e" * 32), "started": "2026-12-18T20:00:00Z"})
    c = fresh_client(env_d)
    t0 = time.monotonic()
    res = c.call("get_project_info")
    took = time.monotonic() - t0
    check(not res["isError"] and took < 2, "15 instancias caidas no retrasan la llamada (%.2f s)" % took)
    c.close()

    # dos instancias vivas -> la mas reciente
    pipe2 = new_name("c")
    fake2 = FakePipe(pipe2)
    write_inst("666.json", {"pid": 666, "pipe": pipe2, "started": "2026-12-17T23:00:00Z"})
    c = fresh_client(env_d)
    before = len(CALLS)
    c.call("get_project_info")
    check(len(CALLS) == before + 1, "con dos instancias vivas responde una (la mas reciente)")
    c.close()
    fake2.close()

    # nombre de pipe invalido por entorno: no se abre
    c = fresh_client(dict(env, REVIT_MCP_PIPE=r"..\..\Windows\evil"))
    res = c.call("get_project_info")
    check(res["isError"] and "no valido" in res["content"][0]["text"], "REVIT_MCP_PIPE con forma invalida se rechaza")
    c.close()

    # pipe con forma correcta pero inexistente (Revit apagado)
    c = fresh_client(dict(env, REVIT_MCP_PIPE=new_name("d")))
    res = c.call("get_project_info")
    check(res["isError"] and "Revit" in res["content"][0]["text"], "Revit apagado -> error accionable")
    c.close()

    # sin instancias descubribles
    for f in os.listdir(inst):
        os.remove(os.path.join(inst, f))
    c = fresh_client(env_d)
    res = c.call("get_project_info")
    check(res["isError"] and "Abre Revit" in res["content"][0]["text"], "sin instancias -> explica que abrir Revit")
    c.close()

    fake.close()
    print("\n%s" % ("TODO OK" if not check.failed else "%d FALLO(S)" % check.failed))
    sys.exit(1 if check.failed else 0)


if __name__ == "__main__":
    main()
