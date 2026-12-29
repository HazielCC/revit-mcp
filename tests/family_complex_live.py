"""Pruebas COMPLEJAS de creacion de familias (mesa, silla, mesa redonda, barandal con barrido, pedestal con fusion,
vacios, errores). Cada escenario construye una familia parametrica con formulas, crea varios tipos, comprueba que la
geometria sigue a los parametros, la carga en un proyecto, coloca una instancia de cada tipo y comprueba su tamano.

Crea archivos temporales (.rfa/.rvt) en %TEMP%. Requiere Revit abierto y sin documentos.
Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []
TOL = 0.003
CYL = 0.008   # el cuadro delimitador de superficies curvas es aproximado


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:1200]))


def near(a, b, tol=TOL):
    return len(a) == len(b) and all(abs(x - y) <= tol for x, y in zip(a, b))


def expect(a, b, what, tol=TOL):
    if not near(a, b, tol):
        raise AssertionError("%s: esperaba %s y Revit dio %s" % (what, [round(x, 3) for x in b], a))


class Fam:
    """Ayudante: una familia abierta en Revit."""

    def __init__(self, c, template, name):
        self.c = c
        r = c.ok("create_family", {"path": os.path.join(t.TMP, name + ".rfa"), "template": template})
        self.title = r["title"]; self.name = name

    def param(self, name, value=None, formula=None, type="length", **kw):
        a = {"name": name, "type": type}
        if value is not None: a["value"] = value
        if formula is not None: a["formula"] = formula
        a.update(kw)
        return self.c.ok("add_family_parameter", a)

    def block(self, **a):
        return self.c.ok("add_family_block", a)

    def type(self, name, **values):
        return self.c.ok("add_family_type", {"name": name, "values": values})

    def info(self):
        return self.c.ok("get_family_info")

    def solids(self):
        return [f for f in self.info()["forms"] if f["solid"]]

    def overall(self):
        return self.info()["overall_size_m"]

    def switch(self, type_name):
        """Hace actual un tipo (add_family_type con un nombre existente no sirve: se usa set_family_type)."""
        return self.c.ok("set_family_type", {"name": type_name})


def project(c):
    c.ok("create_project", {"path": os.path.join(t.TMP, "complejas_dest.rvt"), "template": TEMPLATE})
    ctx = c.ok("get_context")
    dest = [d["title"] for d in ctx["documents"] if "complejas_dest" in d["title"]][0]
    lvl = t.items(c.ok("list_levels", {"document": dest}))[0]["id"]
    return dest, lvl


def deliver(c, fam, dest, lvl, expected):
    """Guarda, carga en el proyecto, coloca una instancia por tipo y compara su tamano con 'expected' {tipo: [x,y,z]}."""
    r = c.ok("save_family", {"document": fam.title, "load_into": dest, "overwrite": True})
    assert r["saved"] and r["family"], r
    fams = c.ok("list_families", {"name_contains": fam.name, "document": dest})
    f = fams["families"][0]
    ids = {x["name"]: x["id"] for x in f["types"]}
    for i, (tname, size) in enumerate(expected.items()):
        assert tname in ids, "falta el tipo %s en el proyecto: %s" % (tname, list(ids))
        inst = c.ok("place_family_instance", {"type_id": ids[tname], "level_id": lvl, "point": [i * 4, 0], "document": dest})
        eid = inst["id"] if isinstance(inst, dict) and "id" in inst else t.items(inst)[0]["id"]
        det = c.ok("inspect_element", {"element_id": eid, "document": dest})
        expect(det["size_m"], size, "instancia del tipo %s" % tname)
    return f


def mesa(c, dest, lvl):
    fam = Fam(c, "Mobiliario m\u00e9trico", "Mesa_mcp")
    for n, v in [("Largo", 1.6), ("Ancho", 0.8), ("Alto", 0.75), ("EspTablero", 0.04), ("LadoPata", 0.06), ("Retranqueo", 0.05)]:
        fam.param(n, v)
    fam.param("AltoPata", formula="Alto - EspTablero")
    fam.param("PataX", formula="Largo / 2 - Retranqueo - LadoPata / 2")
    fam.param("PataY", formula="Ancho / 2 - Retranqueo - LadoPata / 2")
    fam.block(name="Tablero", size={"x": "Largo", "y": "Ancho", "z": "EspTablero"}, center={"x": 0, "y": 0}, base="AltoPata",
              material={"name": "Roble MCP", "color": [180, 130, 80]})
    for sx in ("-", ""):
        for sy in ("-", ""):
            fam.block(name="Pata", size={"x": "LadoPata", "y": "LadoPata", "z": "AltoPata"}, center={"x": sx + "PataX", "y": sy + "PataY"}, base=0)
    expect(fam.overall(), [1.6, 0.8, 0.75], "mesa base")
    sol = fam.solids()
    assert len(sol) == 5, len(sol)
    fam.type("Chica", Largo=1.2, Ancho=0.7, Alto=0.72)
    fam.type("Grande", Largo=2.0, Ancho=1.0, Alto=0.75, EspTablero=0.05, LadoPata=0.08)
    sizes = {"Chica": [1.2, 0.7, 0.72], "Grande": [2.0, 1.0, 0.75]}
    for tname, sz in sizes.items():
        fam.switch(tname)
        expect(fam.overall(), sz, "mesa tipo " + tname)
        info = fam.info()
        v = {p["name"]: p["value"] for p in info["parameters"]}
        legs = [f for f in info["forms"] if f["solid"] and f["size_m"][2] > 0.3 and f["size_m"][0] < 0.2]
        assert len(legs) == 4, "patas: %d" % len(legs)
        for lg in legs:   # cada pata pegada a una esquina, retranqueada
            ex = sz[0] / 2 - v["Retranqueo"] - v["LadoPata"] / 2
            ey = sz[1] / 2 - v["Retranqueo"] - v["LadoPata"] / 2
            assert abs(abs(lg["center_m"][0]) - ex) < TOL and abs(abs(lg["center_m"][1]) - ey) < TOL, (lg["center_m"], ex, ey)
            expect(lg["size_m"], [v["LadoPata"], v["LadoPata"], v["Alto"] - v["EspTablero"]], "pata " + tname)
    fam.switch("Grande")
    f = deliver(c, fam, dest, lvl, sizes)
    assert "obili" in f["category"], "la categoria deberia ser Mobiliario: %s" % f["category"]
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def silla(c, dest, lvl):
    fam = Fam(c, "Mobiliario m\u00e9trico", "Silla_mcp")
    for n, v in [("Ancho", 0.45), ("Fondo", 0.45), ("AltoAsiento", 0.46), ("EspAsiento", 0.04), ("LadoPata", 0.04),
                 ("AltoRespaldo", 0.45), ("EspRespaldo", 0.03)]:
        fam.param(n, v)
    fam.param("AltoPata", formula="AltoAsiento - EspAsiento")
    fam.param("PataX", formula="Ancho / 2 - LadoPata / 2")
    fam.param("PataY", formula="Fondo / 2 - LadoPata / 2")
    fam.param("RespY", formula="Fondo / 2 - EspRespaldo / 2")
    fam.block(name="Asiento", size={"x": "Ancho", "y": "Fondo", "z": "EspAsiento"}, center={"x": 0, "y": 0}, base="AltoPata")
    for sx in ("-", ""):
        for sy in ("-", ""):
            fam.block(name="Pata", size={"x": "LadoPata", "y": "LadoPata", "z": "AltoPata"}, center={"x": sx + "PataX", "y": sy + "PataY"}, base=0)
    fam.block(name="Respaldo", size={"x": "Ancho", "y": "EspRespaldo", "z": "AltoRespaldo"}, center={"x": 0, "y": "RespY"}, base="AltoAsiento")
    expect(fam.overall(), [0.45, 0.45, 0.91], "silla base")
    fam.type("Comedor", Ancho=0.5, Fondo=0.5, AltoAsiento=0.47, AltoRespaldo=0.5)
    fam.type("Barra", Ancho=0.4, Fondo=0.4, AltoAsiento=0.75, AltoRespaldo=0.35)
    sizes = {"Comedor": [0.5, 0.5, 0.97], "Barra": [0.4, 0.4, 1.10]}
    for tname, sz in sizes.items():
        fam.switch(tname)
        expect(fam.overall(), sz, "silla tipo " + tname)
        resp = [f for f in fam.solids() if f["size_m"][1] < 0.05 and f["size_m"][0] > 0.3][0]
        assert resp["center_m"][1] > 0, "el respaldo debe quedar atras (+y): %s" % resp["center_m"]
    deliver(c, fam, dest, lvl, sizes)
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def mesa_redonda(c, dest, lvl):
    fam = Fam(c, "Mobiliario m\u00e9trico", "MesaRedonda_mcp")
    for n, v in [("Diametro", 0.9), ("Alto", 0.74), ("EspTablero", 0.03), ("DiamPie", 0.08), ("DiamBase", 0.45), ("EspBase", 0.02)]:
        fam.param(n, v)
    fam.param("AltoPie", formula="Alto - EspTablero - EspBase")
    fam.param("BaseTablero", formula="Alto - EspTablero")
    fam.block(name="Tablero", shape="cylinder", size={"diameter": "Diametro", "z": "EspTablero"}, center={"x": 0, "y": 0}, base="BaseTablero")
    fam.block(name="Pie", shape="cylinder", size={"diameter": "DiamPie", "z": "AltoPie"}, center={"x": 0, "y": 0}, base="EspBase")
    fam.block(name="Base", shape="cylinder", size={"diameter": "DiamBase", "z": "EspBase"}, center={"x": 0, "y": 0}, base=0)
    expect(fam.overall(), [0.9, 0.9, 0.74], "mesa redonda base", tol=CYL)
    fam.type("Bistro", Diametro=0.6, Alto=1.05, DiamBase=0.4)
    fam.type("Comedor", Diametro=1.2, Alto=0.75, DiamBase=0.6)
    sizes = {"Bistro": [0.6, 0.6, 1.05], "Comedor": [1.2, 1.2, 0.75]}
    for tname, sz in sizes.items():
        fam.switch(tname)
        expect(fam.overall(), sz, "mesa redonda " + tname, tol=CYL)
    deliver(c, fam, dest, lvl, sizes)
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def barandal(c, dest, lvl):
    fam = Fam(c, "Modelo gen\u00e9rico m\u00e9trico", "Barandal_mcp")
    r = fam.c.ok("add_family_sweep", {"path": [[0, 0], [2, 0], [2, 1.5]], "base_m": 0.9, "profile": {"shape": "circle", "radius_m": 0.025},
                                       "material": {"name": "Acero MCP", "color": [120, 120, 130]}})
    assert r["kind"] == "sweep" and r["solid"], r
    expect([f for f in fam.info()["forms"] if f["type"] == "Sweep"][0]["size_m"], [2.025, 1.525, 0.05], "barandal circular", tol=0.03)
    fam.c.ok("add_family_sweep", {"path": [[0, 0.3], [1.0, 0.3]], "base_m": 0.2, "profile": {"shape": "rectangle", "width_m": 0.06, "height_m": 0.04}})
    forms = [f for f in fam.info()["forms"]]
    assert sum(1 for f in forms if f["type"] == "Sweep") == 2, [f["type"] for f in forms]
    rect = [f for f in forms if f["type"] == "Sweep"][-1]
    expect(rect["size_m"], [1.0, 0.06, 0.04], "barrido rectangular (ancho horizontal, alto vertical)", tol=0.012)
    for bad in ({"path": [[0, 0]], "profile": {"shape": "circle", "radius_m": 0.02}},
                {"path": [[0, 0], [0, 0]], "profile": {"shape": "circle", "radius_m": 0.02}},
                {"path": [[0, 0], [1, 0]], "profile": {"shape": "circle", "radius_m": 0}}):
        c.fails("add_family_sweep", bad)
    deliver(c, fam, dest, lvl, {})
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def pedestal(c, dest, lvl):
    fam = Fam(c, "Modelo gen\u00e9rico m\u00e9trico", "Pedestal_mcp")
    r = c.ok("add_family_blend", {"bottom": {"shape": "rectangle", "width_m": 0.6, "depth_m": 0.6}, "top": {"shape": "rectangle", "width_m": 0.3, "depth_m": 0.3},
                                  "height_m": 0.5, "base_m": 0.0})
    assert r["kind"] == "blend", r
    expect(r["size_m"], [0.6, 0.6, 0.5], "pedestal rectangular")
    c.ok("add_family_blend", {"bottom": {"shape": "circle", "radius_m": 0.2}, "top": {"shape": "circle", "radius_m": 0.1}, "height_m": 0.4, "base_m": 0.5})
    expect(fam.overall(), [0.6, 0.6, 0.9], "pedestal apilado")
    c.fails("add_family_blend", {"bottom": {"shape": "rectangle", "width_m": 0.6, "depth_m": 0.6}, "top": {"shape": "circle", "radius_m": 0.1}, "height_m": 0.5}, contains="misma forma")
    c.fails("add_family_blend", {"bottom": {"shape": "circle", "radius_m": 0.2}, "top": {"shape": "circle", "radius_m": 0.1}, "height_m": 0})
    deliver(c, fam, dest, lvl, {})
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def vacio(c, dest, lvl):
    fam = Fam(c, "Modelo gen\u00e9rico m\u00e9trico", "Tablero_agujero_mcp")
    fam.param("Largo", 1.0); fam.param("Ancho", 0.6); fam.param("Esp", 0.04)
    fam.block(name="Tablero", size={"x": "Largo", "y": "Ancho", "z": "Esp"}, center={"x": 0, "y": 0}, base=0)
    v = c.ok("add_family_block", {"name": "Agujero", "shape": "cylinder", "size": {"diameter": 0.1, "z": 0.2}, "center": {"x": 0.2, "y": 0}, "base": -0.05, "solid": False})
    assert v["solid"] is False, v
    forms = fam.info()["forms"]
    assert sum(1 for f in forms if not f["solid"]) == 1 and sum(1 for f in forms if f["solid"]) == 1, forms
    expect(fam.overall(), [1.0, 0.6, 0.04], "el vacio no cuenta en el tamano total")
    fam.type("Largo2", Largo=1.4)
    fam.switch("Largo2")
    expect(fam.overall(), [1.4, 0.6, 0.04], "tablero con agujero, tipo Largo2")
    deliver(c, fam, dest, lvl, {"Largo2": [1.4, 0.6, 0.04]})
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def errores(c, dest, lvl):
    fam = Fam(c, "Modelo gen\u00e9rico m\u00e9trico", "Errores_mcp")
    fam.param("A", 1.0)
    n0 = len(fam.info()["forms"])
    c.fails("add_family_block", {"size": {"x": "NoExiste", "y": 1, "z": 1}}, contains="NoExiste")
    c.fails("add_family_block", {"size": {"x": 1, "y": 1, "z": 1}, "center": {"x": "NoExiste2", "y": 0}}, contains="NoExiste2")
    c.fails("add_family_block", {"size": {"x": 0, "y": 1, "z": 1}})
    c.fails("add_family_block", {"size": {"x": -1, "y": 1, "z": 1}})
    c.fails("add_family_block", {"size": {"x": 1, "y": 1}})
    assert len(fam.info()["forms"]) == n0, "un bloque fallido dejo geometria a medias"
    c.fails("add_family_parameter", {"name": "B", "formula": "NoExiste * 2"}, contains="NoExiste")
    fam.param("B", formula="A * 2")
    c.fails("set_family_formula", {"parameter": "A", "formula": "B + 1"}, contains="circular")
    c.fails("set_family_formula", {"parameter": "NoHay", "formula": "A"}, contains="NoHay")
    c.ok("set_family_formula", {"parameter": "B", "formula": "A * 3"})
    v = {p["name"]: p["value"] for p in fam.info()["parameters"]}
    assert abs(v["B"] - 3.0) < TOL, v
    c.fails("add_family_type", {"name": "T", "values": {"B": 5}}, contains="formula")
    c.ok("set_family_formula", {"parameter": "B", "formula": ""})     # quita la formula
    c.ok("add_family_type", {"name": "T2", "values": {"B": 5}})
    c.fails("set_family_type", {"name": "NoExisteTipo"}, contains="NoExisteTipo")
    c.ok("close_project", {"confirm": True, "save": False, "document": fam.title})


def main():
    c = t.Client(timeout=300)
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    dest, lvl = project(c)
    step("errores claros y sin geometria a medias / formulas circulares", lambda: errores(c, dest, lvl))
    step("mesa parametrica: 4 patas por formulas, 2 tipos, categoria y colocacion", lambda: mesa(c, dest, lvl))
    step("silla: asiento, patas y respaldo; tipos Comedor y Barra", lambda: silla(c, dest, lvl))
    step("mesa redonda con cilindros parametricos", lambda: mesa_redonda(c, dest, lvl))
    step("barandal con barrido (circulo y rectangulo)", lambda: barandal(c, dest, lvl))
    step("pedestal con fusion (rectangulo y circulo)", lambda: pedestal(c, dest, lvl))
    step("tablero con agujero (vacio)", lambda: vacio(c, dest, lvl))
    try:
        c.call("close_project", {"confirm": True, "save": False, "document": dest})
    except Exception:
        pass
    if fails:
        print("\n%d FALLO(S): %s" % (len(fails), fails)); return 1
    print("\nTODO OK"); return 0


if __name__ == "__main__":
    sys.exit(main())
