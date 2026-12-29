"""ATENCION: crea ~15 proyectos temporales que Revit agrega a "Recientes" (limpiar con tests/clean_recent.py).

Pruebas de integracion contra un Revit 2025 REAL (con el add-in cargado). Solo stdlib.

Uso:  python tests/integration_live.py [-k texto] [--keep]
Requiere Revit abierto con el add-in. Trabaja solo con proyectos temporales nuevos (nunca toca
proyectos del usuario) y los cierra SIN guardar al terminar. Sale con codigo 1 si algo falla.
"""
import json, os, subprocess, sys, tempfile, threading, time, traceback

SERVER = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "mcp_server", "revit_mcp_server.py")
TMP = tempfile.mkdtemp(prefix="revit_mcp_it_")


class Client:
    def __init__(self, timeout=60):
        env = {k: v for k, v in os.environ.items() if not k.startswith("REVIT_MCP_")}
        self.p = subprocess.Popen([sys.executable, "-I", SERVER], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, text=True, encoding="utf-8", env=env)
        self.n = 0
        self.timeout = timeout
        self.rpc("initialize", {"protocolVersion": "2025-06-18"})

    def rpc(self, method, params=None):
        self.n += 1
        self.p.stdin.write(json.dumps({"jsonrpc": "2.0", "id": self.n, "method": method, "params": params or {}}) + "\n")
        self.p.stdin.flush()
        box = []
        t = threading.Thread(target=lambda: box.append(self.p.stdout.readline()), daemon=True)
        t.start(); t.join(self.timeout)
        if not box or not box[0]:
            raise TimeoutError("sin respuesta del servidor MCP en %ss (%s)" % (self.timeout, method))
        return json.loads(box[0])

    def call(self, name, args=None):
        """-> (is_error, texto_principal, avisos)"""
        r = self.rpc("tools/call", {"name": name, "arguments": args or {}})
        if "error" in r:
            return True, r["error"]["message"], None
        res = r["result"]
        texts = [c.get("text", "[imagen]") for c in res["content"]]
        return res["isError"], texts[0], (texts[1] if len(texts) > 1 else None)

    def ok(self, name, args=None):
        err, text, notes = self.call(name, args)
        if err:
            raise AssertionError("%s fallo: %s" % (name, text[:300]))
        try:
            return json.loads(text)
        except ValueError:
            return text

    def fails(self, name, args=None, contains=None):
        err, text, _ = self.call(name, args)
        if not err:
            raise AssertionError("%s deberia fallar pero funciono: %s" % (name, text[:200]))
        if contains and contains.lower() not in text.lower():
            raise AssertionError("%s fallo con otro mensaje (esperaba '%s'): %s" % (name, contains, text[:300]))
        return text

    def close(self):
        try:
            self.p.stdin.close(); self.p.wait(10)
        except Exception:
            self.p.kill()


def check(cond, msg):
    if not cond:
        raise AssertionError(msg)


def items(x):
    """Lista de elementos de una respuesta (lista directa o dict con 'elements'/'items')."""
    if isinstance(x, list):
        return x
    for k in ("elements", "items", "levels", "views", "sheets", "types", "rooms"):
        if isinstance(x, dict) and isinstance(x.get(k), list):
            return x[k]
    raise AssertionError("no encuentro lista en: %s" % str(x)[:200])


def new_project(c, name):
    path = os.path.join(TMP, name + ".rvt")
    c.ok("create_project", {"path": path})
    return path


def level_id(c, name="Nivel 1"):
    """Id del nivel por nombre (list_levels viene ordenada por elevacion; el primero puede no tener planta)."""
    lv = items(c.ok("list_levels"))
    for x in lv:
        if x["name"] == name:
            return x["id"]
    return lv[0]["id"]


def close_all(c):
    for _ in range(6):
        docs = c.ok("get_context")["documents"]
        if not docs:
            return
        c.call("close_project", {"confirm": True, "save": False, "document": docs[-1]["title"]} if len(docs) > 1
               else {"confirm": True, "save": False})
        time.sleep(5)
    raise AssertionError("no se pudieron cerrar los documentos de prueba")


# ----------------------------------------------------------------------------- pruebas
TESTS = []


def test(f):
    TESTS.append(f)
    return f


@test
def t01_conexion_y_ping(c):
    ctx = c.ok("get_context")
    check("documents" in ctx, "get_context sin 'documents'")
    check(c.p.poll() is None, "el servidor murio")


@test
def t02_proyecto_nuevo_y_nunca_sobrescribe(c):
    path = new_project(c, "base")
    check(os.path.isfile(path), "create_project no creo el archivo")
    check(len(c.ok("get_context")["documents"]) == 1, "deberia haber 1 documento")
    c.fails("create_project", {"path": path})                       # no sobrescribir
    c.fails("create_project", {"path": "relativo.rvt"})
    c.fails("create_project", {"path": os.path.join(TMP, "x.txt")})
    c.fails("create_project", {"path": "\\\\servidor\\share\\x.rvt"})  # red: no permitido
    check(len(c.ok("get_context")["documents"]) == 1, "los rechazos no deben cambiar nada")


@test
def t03_niveles_unidades_y_unicode(c):
    base = len(items(c.ok("list_levels")))
    r = c.ok("create_level", {"elevation_m": 3.2, "name": "Nivel ñandú 日本 áé"})
    lv = items(c.ok("list_levels"))
    check(len(lv) == base + 1, "create_level no agrego un nivel")
    mine = [x for x in lv if "ñandú" in json.dumps(x, ensure_ascii=False)]
    check(mine, "el nombre unicode no sobrevivio")
    check("3.2" in json.dumps(mine[0]), "la elevacion deberia verse como 3.2 m: %s" % mine[0])
    c.fails("create_level", {"elevation_m": 3.2, "name": "Nivel ñandú 日本 áé"})   # nombre duplicado
    c.fails("create_level", {"elevation_m": 99999})
    c.fails("create_level", {"elevation_m": "alto"})
    c.fails("create_level", {"elevation_m": float("nan")})
    c.fails("create_level", {"elevation_m": 1, "name": ""})


@test
def t04_muros_y_validaciones(c):
    L = level_id(c)
    w = c.ok("create_wall", {"level_id": L, "start": [0, 0], "end": [5, 0], "height_m": 3})
    check(abs(w["length_m"] - 5) < 1e-3, "longitud 5 m: %s" % w)
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [0, 0]})               # largo cero
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [0.001, 0]})           # muy corto
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [1, 0], "wall_type": "NoExiste"})
    c.fails("create_wall", {"level_id": w["id"], "start": [0, 0], "end": [1, 1]}, )       # id que no es nivel
    c.fails("create_wall", {"level_id": 999999999, "start": [0, 0], "end": [1, 1]})
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [1, 1], "height_m": -3})
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [1, 1], "height_m": 0})
    c.fails("create_wall", {"level_id": L, "start": [0, 0], "end": [1e7, 1]})
    total = c.ok("get_elements_by_category", {"category": "Walls"})
    check(total["total"] == 1, "solo debe existir el muro valido, hay %s" % total["total"])


@test
def t05_parametros_lectura_escritura(c):
    L = level_id(c)
    wid = c.ok("get_elements_by_category", {"category": "Walls"})["elements"][0]["id"]
    c.ok("set_parameter", {"element_id": wid, "name": "Comentarios", "value": "hola ñ 日本 \"comillas\""})
    ps = json.dumps(c.ok("get_element_parameters", {"element_id": wid}), ensure_ascii=False)
    check("hola ñ 日本" in ps, "el comentario no se guardo/leyo igual")
    c.fails("set_parameter", {"element_id": wid, "name": "ParametroQueNoExiste", "value": "x"})
    c.fails("set_parameter", {"element_id": wid, "name": "Longitud", "value": "5"})            # solo lectura
    c.fails("set_parameter", {"element_id": 999999999, "name": "Comentarios", "value": "x"})
    c.fails("get_element_parameters", {"element_id": 999999999})
    c.fails("set_parameter", {"element_id": wid, "name": "Comentarios"})                       # falta value
    c.ok("set_parameter", {"element_id": wid, "name": "Comentarios", "value": ""})             # vaciar permitido
    big = "x" * 5000
    r = c.call("set_parameter", {"element_id": wid, "name": "Comentarios", "value": big})
    check(isinstance(r[0], bool), "debe responder (ok o error), no colgarse")


@test
def t06_seleccion(c):
    wid = c.ok("get_elements_by_category", {"category": "Walls"})["elements"][0]["id"]
    c.ok("select_elements", {"element_ids": [wid]})
    sel = json.dumps(c.ok("get_selection"))
    check(str(wid) in sel, "la seleccion no refleja el muro")
    c.ok("select_elements", {"element_ids": []}) if False else None
    r = c.ok("select_elements", {"element_ids": [999999999]})            # no existe: no falla, lo informa
    check(r["selected"] == 0 and 999999999 in r["missing_ids"], "missing_ids: %s" % r)
    c.fails("select_elements", {"element_ids": list(range(1, 2000))})   # exceso


@test
def t07_borrado_seguro(c):
    L = level_id(c)
    a = c.ok("create_wall", {"level_id": L, "start": [0, 5], "end": [3, 5]})["id"]
    c.fails("delete_elements", {"element_ids": [a]})                                 # sin confirm
    c.fails("delete_elements", {"element_ids": [a], "confirm": False})
    c.fails("delete_elements", {"element_ids": list(range(1, 60)), "confirm": True})  # > 50
    before = c.ok("get_elements_by_category", {"category": "Walls"})["total"]
    r = c.call("delete_elements", {"element_ids": [a], "confirm": True})
    check(not r[0], "borrado valido fallo: %s" % r[1])
    after = c.ok("get_elements_by_category", {"category": "Walls"})["total"]
    check(after == before - 1, "el borrado no se reflejo (%s -> %s)" % (before, after))
    c.fails("delete_elements", {"element_ids": [a], "confirm": True})                # ya no existe
    check(c.ok("get_context")["documents"], "el documento debe seguir abierto")


@test
def t08_change_set_en_avisos(c):
    L = level_id(c)
    err, text, notes = c.call("create_wall", {"level_id": L, "start": [0, 9], "end": [2, 9]})
    check(not err, text)
    check(notes and "change_set" in notes, "falta change_set en los avisos: %r" % notes)


@test
def t09_pisos_habitaciones(c):
    close_all(c)
    new_project(c, "pisos")
    L = level_id(c)
    for x0, x1 in ((0, 5), (6, 9), (10, 12)):
        for a, b in (([x0, 0], [x1, 0]), ([x1, 0], [x1, 4]), ([x1, 4], [x0, 4]), ([x0, 4], [x0, 0])):
            c.ok("create_wall", {"level_id": L, "start": a, "end": b, "height_m": 3})
    lv = [x for x in items(c.ok("list_levels")) if x["name"].startswith("Zapata")][0]["id"]
    c.fails("create_room", {"level_id": lv, "point": [2.5, 2]}, "planta")         # nivel sin vista de planta
    c.fails("create_room", {"level_id": L, "point": [30, 30]}, "recinto")
    r = c.ok("create_room", {"level_id": L, "point": [2.5, 2], "name": "Sala ñ", "number": "101"})
    check(abs(r["area_m2"] - 18.24) < 0.05, "area esperada 18.24, fue %s" % r["area_m2"])
    c.fails("create_room", {"level_id": L, "point": [2.5, 2]}, "existe")
    c.fails("create_room", {"level_id": L, "name": "x"})                                # name sin point
    auto = c.ok("create_room", {"level_id": L})
    check(auto["created"] == 2, "debia crear 2 habitaciones: %s" % auto)
    c.fails("create_room", {"level_id": L})                                             # ya no quedan
    check(c.ok("get_elements_by_category", {"category": "Rooms"})["total"] == 3, "deben ser 3 habitaciones")
    f = c.ok("create_floor", {"level_id": L, "boundary": [[0, 0], [5, 0], [5, 4], [0, 4]]})
    check(abs(f["area_m2"] - 20) < 0.01, "piso 20 m2: %s" % f)
    f2 = c.ok("create_floor", {"level_id": L, "boundary": [[20, 0], [23, 0], [23, 2], [22, 2], [22, 4], [20, 4]]})
    check(abs(f2["area_m2"] - 10) < 0.01, "piso en L = 10 m2: %s" % f2)
    c.fails("create_floor", {"level_id": L, "boundary": [[0, 0], [5, 4], [5, 0], [0, 4]]}, "cruza")
    c.fails("create_floor", {"level_id": L, "boundary": [[0, 0], [1, 0], [2, 0]]})
    c.fails("create_floor", {"level_id": L, "boundary": [[0, 0], [5, 0], [5, 4]], "floor_type": "NoExiste"})
    ft = items(c.ok("list_floor_types"))
    check(ft and "thickness_m" in ft[0], "list_floor_types incompleto")


@test
def t10_laminas_vistas(c):
    r = c.ok("create_sheet", {"number": "A-101", "name": "Planta ñ"})
    check(r, "create_sheet sin respuesta")
    c.fails("create_sheet", {"number": "A-101", "name": "Duplicada"})
    c.fails("create_sheet", {"number": "", "name": "x"})
    check("A-101" in json.dumps(c.ok("list_sheets")), "la lamina no aparece en list_sheets")
    check(items(c.ok("list_views")), "list_views vacio")
    check(len(items(c.ok("list_views", {"limit": 1}))) == 1, "limit=1 no se respeta")
    c.fails("list_views", {"limit": 0})
    c.fails("list_views", {"limit": 10 ** 9})
    info = c.ok("get_project_info")
    check(isinstance(info, dict) and info, "get_project_info vacio")


@test
def t11_categorias_y_limites(c):
    c.fails("get_elements_by_category", {"category": "NoExisteEstaCategoria"})
    c.fails("get_elements_by_category", {"category": ""})
    r = c.ok("get_elements_by_category", {"category": "Walls", "limit": 1})
    check(len(r["elements"]) <= 1, "limit no respetado")
    big = c.ok("get_elements_by_category", {"category": "Walls", "limit": 500})
    check(big["total"] >= 1, "total")
    # Una categoria con muchos elementos no debe exceder el tope de respuesta
    err, text, _ = c.call("get_elements_by_category", {"category": "Lines", "limit": 500})
    check(len(text) <= 40000, "respuesta sin tope: %d chars" % len(text))


@test
def t12_varios_documentos(c):
    base = c.ok("get_context")["documents"]
    new_project(c, "segundo")
    docs = c.ok("get_context")["documents"]
    check(len(docs) == len(base) + 1, "debe haber un documento mas")
    titles = [d["title"] for d in docs]
    first = [t for t in titles if "pisos" in t.lower()]
    check(first, "no encuentro el proyecto 'pisos' entre %s" % titles)
    other = c.ok("get_elements_by_category", {"category": "Rooms", "document": first[0]})
    check(other["total"] == 3, "el documento 'pisos' debe tener 3 habitaciones, tiene %s" % other["total"])
    mine = c.ok("get_elements_by_category", {"category": "Rooms"})
    check(mine["total"] in (0, 3), "documento activo ambiguo")
    c.fails("get_elements_by_category", {"category": "Rooms", "document": "NoExiste.rvt"})
    c.fails("select_elements", {"element_ids": [1], "document": first[0]})   # solo en el activo


@test
def t13_guardar_cerrar_reabrir(c):
    close_all(c)
    path = new_project(c, "persist")
    L = level_id(c)
    c.ok("create_wall", {"level_id": L, "start": [0, 0], "end": [4, 0]})
    c.fails("close_project", {})                                                  # sin confirm
    c.fails("close_project", {"confirm": True})                                   # sin save explicito
    c.ok("close_project", {"confirm": True, "save": True})
    time.sleep(6)
    check(not c.ok("get_context")["documents"], "no se cerro")
    c.fails("close_project", {"confirm": True, "save": False})                     # nada que cerrar
    c.ok("open_project", {"path": path})
    check(c.ok("get_elements_by_category", {"category": "Walls"})["total"] == 1, "el muro no persistio")
    c.fails("create_level", {"elevation_m": 2}, "backup_project")          # proyecto existente: exige copia
    check(os.path.isfile(c.ok("backup_project")["backup_path"]), "backup_project")
    c.fails("open_project", {"path": os.path.join(TMP, "noexiste.rvt")})
    c.fails("open_project", {"path": "relativo.rvt"})
    c.fails("open_project", {"path": os.path.join(TMP, "x.txt")})
    L = level_id(c)
    c.ok("create_wall", {"level_id": L, "start": [0, 3], "end": [4, 3]})
    c.ok("close_project", {"confirm": True, "save": False})                        # descarta
    time.sleep(6)
    c.ok("open_project", {"path": path})
    check(c.ok("get_elements_by_category", {"category": "Walls"})["total"] == 1, "save=false debia descartar")


@test
def t14_carga_secuencial(c):
    L = level_id(c)
    t0 = time.time()
    for i in range(40):
        c.ok("list_levels")
    for i in range(10):
        c.ok("create_wall", {"level_id": L, "start": [i, 20], "end": [i + 0.5, 20]})
    check(time.time() - t0 < 60, "50 llamadas tardaron %.1fs" % (time.time() - t0))
    check(c.ok("get_elements_by_category", {"category": "Walls"})["total"] == 11, "conteo de muros tras la rafaga")


@test
def t15_clientes_concurrentes(c):
    """Varios servidores MCP a la vez contra el mismo Revit: ninguna respuesta debe mezclarse ni perderse."""
    L = level_id(c)
    results, errs = [], []

    def worker(k):
        cl = Client()
        try:
            for i in range(8):
                r = cl.ok("create_wall", {"level_id": L, "start": [k * 3, 40 + i], "end": [k * 3 + 1, 40 + i]})
                results.append(r["id"])
        except Exception as e:
            errs.append("worker %d: %s" % (k, e))
        finally:
            cl.close()

    ths = [threading.Thread(target=worker, args=(k,)) for k in range(4)]
    [t.start() for t in ths]; [t.join(180) for t in ths]
    check(not errs, "; ".join(errs))
    check(len(results) == 32 and len(set(results)) == 32, "faltan o se repiten ids: %d/%d" % (len(set(results)), len(results)))


@test
def t16_argumentos_hostiles(c):
    hostile = [
        ("get_elements_by_category", {"category": "Walls; DROP"}),
        ("get_elements_by_category", {"category": 5}),
        ("get_element_parameters", {"element_id": "1"}),
        ("get_element_parameters", {"element_id": 1.5}),
        ("get_element_parameters", {"element_id": True}),
        ("get_element_parameters", {"element_id": -1}),
        ("get_element_parameters", {"element_id": 2 ** 70}),
        ("create_level", {"elevation_m": None}),
        ("create_wall", {"level_id": 1, "start": [0], "end": [1, 1]}),
        ("create_wall", {"level_id": 1, "start": "0,0", "end": [1, 1]}),
        ("create_sheet", {"number": "x" * 100000, "name": "y"}),
        ("set_parameter", {"element_id": 1, "name": "x" * 100000, "value": 1}),
        ("select_elements", {"element_ids": "1,2"}),
        ("open_project", {"path": "C:\\Windows\\System32\\cmd.exe"}),
        ("open_project", {"path": "C:\\a\\..\\..\\x.rvt"}),
        ("no_existe", {}),
    ]
    for name, args in hostile:
        err, text, _ = c.call(name, args)
        check(err, "%s %s deberia ser error y fue aceptado" % (name, str(args)[:60]))
    check(c.p.poll() is None, "el servidor murio ante argumentos hostiles")
    check(c.ok("get_context")["documents"], "Revit/servidor quedaron inservibles tras entradas hostiles")


@test
def t17_batch_todo_o_nada(c):
    close_all(c)
    new_project(c, "batch")
    L = level_id(c)

    def walls():
        return c.ok("get_elements_by_category", {"category": "Walls"})["total"]

    def nlevels():
        return len(items(c.ok("list_levels")))
    w0, l0 = walls(), nlevels()
    # exito: nivel nuevo + 4 muros sobre ese nivel (referencia $0.id) + hoja
    ops = [{"tool": "create_level", "arguments": {"elevation_m": 4, "name": "Batch ñ"}}]
    for a, b in (([0, 0], [4, 0]), ([4, 0], [4, 3]), ([4, 3], [0, 3]), ([0, 3], [0, 0])):
        ops.append({"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": a, "end": b}})
    ops.append({"tool": "create_sheet", "arguments": {"number": "B-1", "name": "Batch"}})
    r = c.ok("batch_execute", {"operations": ops})
    check(r["count"] == 6 and len(r["results"]) == 6, "resultados: %s" % r)
    check(walls() == w0 + 4 and nlevels() == l0 + 1, "no se aplico el batch completo")
    # todo o nada: la 3a operacion es invalida (muro de largo cero) -> no debe quedar NADA de lo anterior
    w1, l1 = walls(), nlevels()
    bad = [{"tool": "create_level", "arguments": {"elevation_m": 7, "name": "Fantasma"}},
           {"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [0, 0], "end": [2, 0]}},
           {"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [1, 1], "end": [1, 1]}}]
    msg = c.fails("batch_execute", {"operations": bad}, "revirti")
    check("operacion 2" in msg, "debe indicar cual operacion fallo: %s" % msg[:200])
    check(walls() == w1 and nlevels() == l1, "el batch fallido dejo cambios (walls %s->%s, niveles %s->%s)" % (w1, walls(), l1, nlevels()))
    # un campo inexistente en la referencia tambien revierte todo
    c.fails("batch_execute", {"operations": [
        {"tool": "create_level", "arguments": {"elevation_m": 8}},
        {"tool": "create_wall", "arguments": {"level_id": "$0.noexiste", "start": [0, 0], "end": [2, 0]}}]})
    check(nlevels() == l1, "referencia invalida dejo un nivel")
    # borrado dentro del batch
    ids = [e["id"] for e in c.ok("get_elements_by_category", {"category": "Walls"})["elements"]][:2]
    c.ok("batch_execute", {"operations": [{"tool": "delete_elements", "arguments": {"element_ids": ids, "confirm": True}}]})
    check(walls() == w1 - 2, "delete en batch")


@test
def t18_cierre_final(c):
    close_all(c)


# ----------------------------------------------------------------------------- runner
def main():
    flt = sys.argv[sys.argv.index("-k") + 1] if "-k" in sys.argv else None
    c = Client()
    try:
        ctx = c.call("get_context")
        if ctx[0]:
            print("Revit no responde (%s). Abre Revit con el add-in y reintenta." % ctx[1][:120])
            return 2
        existing = json.loads(ctx[1])["documents"]
        if existing and "--force" not in sys.argv:
            print("Hay documentos abiertos en Revit (%s). Cierralos o usa --force." % [d["title"] for d in existing])
            return 2
    except Exception as e:
        print("No se pudo hablar con el servidor MCP:", e)
        return 2
    fails = 0
    for t in TESTS:
        if flt and flt not in t.__name__:
            continue
        t0 = time.time()
        try:
            t(c)
            print("OK    %-44s %5.1fs" % (t.__name__, time.time() - t0))
        except Exception as e:
            fails += 1
            print("FALLO %-44s %5.1fs\n      %s" % (t.__name__, time.time() - t0, str(e)[:600]))
            if "--trace" in sys.argv:
                traceback.print_exc()
    try:
        close_all(c)
    except Exception as e:
        print("AVISO: no se pudieron cerrar los documentos de prueba:", e)
    c.close()
    import shutil
    shutil.rmtree(TMP, ignore_errors=True)      # los .rvt temporales no se conservan
    print("\n%s (%d pruebas, %d fallos)." % ("TODO OK" if not fails else "HAY FALLOS", len(TESTS), fails))
    print("AVISO: Revit anota estos proyectos temporales en 'Recientes'. Cierra Revit y ejecuta "
          "python tests/clean_recent.py para quitarlos.")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
