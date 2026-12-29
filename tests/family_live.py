"""Prueba viva de la creacion de familias (create_family, add_family_*, save_family con carga en un proyecto).
Crea archivos temporales (.rfa y .rvt) en %TEMP%. Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def close(a, b, tol=0.002):
    return all(abs(x - y) <= tol for x, y in zip(a, b))


def main():
    c = t.Client(timeout=200)
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    S = {}

    def p_tpl():
        r = c.ok("list_family_templates", {"query": "gen"})
        names = [x["name"] for x in r["templates"]]
        assert r["total"] >= 1, r
        pref = [n for n in names if n.lower().replace("\u00e9", "e") in ("modelo generico metrico", "generic model", "metric generic model")]
        assert pref, names
        S["tpl"] = pref[0]
        print("      plantilla:", S["tpl"], "(de %d)" % r["total"])
    step("plantillas de familia", p_tpl)

    def p_create():
        c.fails("create_family", {"path": os.path.join(t.TMP, "x.rfa"), "template": "NoExistePlantilla123"}, contains="plantilla")
        r = c.ok("create_family", {"path": os.path.join(t.TMP, "Caja_mcp.rfa"), "template": S["tpl"]})
        S["fam"] = r["title"]
        c.fails("create_family", {"path": os.path.join(t.TMP, "Caja_mcp.rfa"), "template": S["tpl"]}, contains="Ya existe")
    step("create_family (y rechaza existente/plantilla falsa)", p_create)

    def p_box():
        r = c.ok("add_family_box", {"width_m": 0.6, "depth_m": 0.4, "height_m": 0.9, "material": {"name": "Madera MCP", "color": [150, 100, 60]}})
        assert close(r["size_m"], [0.6, 0.4, 0.9]), r
        print("      caja:", r["size_m"], "alineadas:", r["aligned_edges"], r["notes"])
        i = c.ok("get_family_info")
        names = {x["name"] for x in i["parameters"]}
        assert {"Ancho", "Fondo", "Altura", "Material"} <= names, names
        c.fails("add_family_box", {}, contains="Ya existe")
    step("add_family_box parametrica", p_box)

    def p_types():
        c.ok("add_family_type", {"name": "Grande", "values": {"Ancho": 1.2, "Fondo": 0.8, "Altura": 1.5}})
        i = c.ok("get_family_info")
        assert i["current_type"] == "Grande" and len(i["types"]) == 2, i["types"]
        box = [f for f in i["forms"] if f["type"] == "Extrusion"][0]
        assert close(box["size_m"], [1.2, 0.8, 1.5]), "la geometria no siguio al parametro: %s" % box["size_m"]
        c.fails("add_family_type", {"name": "Grande"}, contains="Ya existe")
        c.fails("add_family_type", {"name": "Otro", "values": {"NoExiste": 1}}, contains="No existe el parametro")
    step("add_family_type: la geometria sigue a los parametros", p_types)

    def p_more():
        r = c.ok("add_family_extrusion", {"profile": {"shape": "circle", "radius_m": 0.15, "center": [2, 0]}, "height_m": 2.0})
        assert close(r["size_m"], [0.3, 0.3, 2.0]), r
        r = c.ok("add_family_extrusion", {"profile": {"shape": "polygon", "points": [[3, 0], [4, 0], [3.5, 1]]}, "height_m": 0.5, "base_m": 0.2})
        assert abs(r["size_m"][2] - 0.5) < 0.002, r
        r = c.ok("add_family_revolve", {"points": [[0, 0], [0.4, 0], [0.4, 0.1], [0.1, 0.2], [0.1, 1.0], [0, 1.0]]})
        assert r["size_m"][2] > 0.9, r
        c.ok("add_family_parameter", {"name": "Codigo", "type": "text", "instance": True, "group": "data", "value": "ABC-1"})
        c.ok("add_family_parameter", {"name": "Giro", "type": "angle", "value": 45})
        c.fails("add_family_parameter", {"name": "Codigo"}, contains="Ya existe")
        i = c.ok("get_family_info")
        v = {x["name"]: x["value"] for x in i["parameters"]}
        assert v["Codigo"] == "ABC-1" and abs(v["Giro"] - 45) < 0.01, v
    step("extrusiones, revolucion y parametros de texto/angulo", p_more)

    def p_save():
        r = c.ok("save_family", {})
        assert r["saved"] and os.path.exists(r["path"]) and r["size_kb"] > 50, r
        print("      .rfa: %d KB" % r["size_kb"])
    step("save_family", p_save)

    def p_load():
        c.ok("create_project", {"path": os.path.join(t.TMP, "familia_dest.rvt"), "template": TEMPLATE})
        proj = c.ok("get_context")
        titles = [d["title"] for d in proj["documents"]]
        dest = [x for x in titles if "familia_dest" in x][0]
        r = c.ok("save_family", {"document": S["fam"], "load_into": dest})
        assert r.get("family") and "Grande" in r["types"], r
        fams = c.ok("list_families", {"name_contains": "Caja_mcp", "document": dest})
        assert fams["total"] >= 1, fams
        lvl = t.items(c.ok("list_levels", {"document": dest}))[0]["id"]
        sym = [x for x in fams["families"][0]["types"] if x["name"] == "Grande"][0]["id"]
        inst = c.ok("place_family_instance", {"type_id": sym, "level_id": lvl, "point": [2, 2], "document": dest})
        assert inst, inst
        r = c.ok("save_family", {"document": S["fam"], "load_into": dest})
        assert "note" in r, "segunda carga sin overwrite debia conservar la existente: %s" % r
        r = c.ok("save_family", {"document": S["fam"], "load_into": dest, "overwrite": True})
        assert r.get("family"), r
        c.ok("close_project", {"confirm": True, "save": False, "document": dest})
    step("save_family + load_into: aparece en el proyecto y se coloca", p_load)

    c.call("close_project", dict({"confirm": True, "save": False}, **({"document": S["fam"]} if "fam" in S else {})))
    if fails:
        print("\n%d FALLO(S): %s" % (len(fails), fails)); return 1
    print("\nTODO OK"); return 0


if __name__ == "__main__":
    sys.exit(main())
