"""Prueba viva (exploratoria): ¿se puede crear una PUERTA/VENTANA propia desde las plantillas de familia y usarla en un muro?
Necesita Revit abierto y SIN documentos. Crea archivos temporales en %TEMP%. Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:1200]))


def norm(n):
    return n.lower().replace("\u00e9", "e").replace("\u00ed", "i").replace("\ufffd", "e").strip()


def main():
    c = t.Client(timeout=300)
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    S = {}
    c.ok("create_project", {"path": os.path.join(t.TMP, "casa_puerta.rvt"), "template": TEMPLATE})

    def p_tpl():
        r = c.ok("list_family_templates", {"query": "puerta"}); print("      puertas:", [x["name"] for x in r["templates"]])
        S["door_tpl"] = [x["name"] for x in r["templates"] if norm(x["name"]) == "puerta metrica"][0]
        r = c.ok("list_family_templates", {"query": "ventana"}); print("      ventanas:", [x["name"] for x in r["templates"]])
        S["win_tpl"] = [x["name"] for x in r["templates"] if norm(x["name"]) == "ventana metrica"][0]
    step("plantillas de puerta y ventana", p_tpl)

    def contexts():
        return [d["title"] for d in c.ok("get_context")["documents"]]

    def p_proj():
        S["proj"] = [x for x in contexts() if "casa_puerta" in x][0]
        S["L1"] = sorted(t.items(c.ok("list_levels", {"document": S["proj"]})), key=lambda x: x["elevation_m"])[0]["id"]
        S["wall"] = c.ok("create_wall", {"level_id": S["L1"], "start": [0, 0], "end": [8, 0], "height_m": 2.8, "document": S["proj"]})["id"]
    step("proyecto y muro de prueba", p_proj)

    def make(kind, tpl, base, types, wp):
        r = c.ok("create_family", {"path": os.path.join(t.TMP, base + ".rfa"), "template": tpl})
        fam = r["title"]
        for nm, vals in types:
            c.ok("add_family_type", {"name": nm, "values": vals, "document": fam})
        info = c.ok("get_family_info", {"document": fam})
        print("      %s tipos: %s" % (kind, [x if isinstance(x, str) else x.get("name") for x in info["types"]]))
        r = c.ok("save_family", {"document": fam, "load_into": S["proj"]})
        assert r.get("family"), r
        c.call("close_project", {"confirm": True, "save": False, "document": fam})
        cat = "Doors" if kind == "puerta" else "Windows"
        fams = c.ok("list_families", {"name_contains": base, "document": S["proj"]})
        assert fams["total"] >= 1, fams
        out = {}
        for ty in fams["families"][0]["types"]:
            out[ty["name"]] = ty["id"]
        return out

    def p_door():
        ids = make("puerta", S["door_tpl"], "Puerta_mcp", [("0.90 x 2.10", {"Anchura": 0.9, "Altura": 2.1}), ("1.20 x 2.40", {"Anchura": 1.2, "Altura": 2.4})], None)
        a0 = c.ok("get_quantities", {"category": "Walls", "group_by": "none", "document": S["proj"]})["groups"][0]["area_m2"]
        inst = c.ok("place_family_instance", {"type_id": ids["0.90 x 2.10"], "level_id": S["L1"], "point": [2, 0], "host_id": S["wall"], "document": S["proj"]})
        inst2 = c.ok("place_family_instance", {"type_id": ids["1.20 x 2.40"], "level_id": S["L1"], "point": [5, 0], "host_id": S["wall"], "document": S["proj"]})
        d1 = c.ok("inspect_element", {"element_id": inst["id"], "document": S["proj"]}); d2 = c.ok("inspect_element", {"element_id": inst2["id"], "document": S["proj"]})
        print("      puerta 0.90x2.10:", d1["size_m"], "| 1.20x2.40:", d2["size_m"])
        assert 0.85 <= d1["size_m"][0] <= 1.05 and 2.05 <= d1["size_m"][2] <= 2.2, d1["size_m"]
        assert 1.15 <= d2["size_m"][0] <= 1.35 and 2.35 <= d2["size_m"][2] <= 2.5, d2["size_m"]
        a1 = c.ok("get_quantities", {"category": "Walls", "group_by": "none", "document": S["proj"]})["groups"][0]["area_m2"]
        print("      area del muro: %s -> %s (hueco esperado ~%.2f m2)" % (a0, a1, 0.9 * 2.1 + 1.2 * 2.4))
        assert 3.5 < a0 - a1 < 5.5, (a0, a1)
    step("puerta propia desde plantilla: dos tamanos, colocada y con hueco en el muro", p_door)

    def p_win():
        ids = make("ventana", S["win_tpl"], "Ventana_mcp", [("1.50 x 1.20", {"Anchura": 1.5, "Altura": 1.2})], None)
        inst = c.ok("place_family_instance", {"type_id": ids["1.50 x 1.20"], "level_id": S["L1"], "point": [7, 0], "host_id": S["wall"], "elevation_m": 0.9, "document": S["proj"]})
        d = c.ok("inspect_element", {"element_id": inst["id"], "document": S["proj"]})
        print("      ventana 1.50x1.20:", d["size_m"])
        assert 1.45 <= d["size_m"][0] <= 1.7 and 1.15 <= d["size_m"][2] <= 1.35, d["size_m"]
    step("ventana propia desde plantilla", p_win)

    def p_macro():
        fol = os.path.join(os.path.expanduser("~"), ".revit-mcp", "families")
        for f in ("PuertaMacro_mcp.rfa", "VentanaMacro_mcp.rfa", "Dup_mcp.rfa"):     # solo los archivos de esta prueba
            if os.path.exists(os.path.join(fol, f)): os.remove(os.path.join(fol, f))
        r = c.ok("create_opening_family", {"kind": "door", "name": "PuertaMacro_mcp", "sizes": [{"width_m": 0.8, "height_m": 2.1, "name": "Bano 0.80"}, {"width_m": 0.9, "height_m": 2.1}, {"width_m": 1.0, "height_m": 2.2}]})
        print("      tipos:", r["types"])
        assert set(r["types"]) == {"Bano 0.80", "0.90 x 2.10", "1.00 x 2.20"}, r["types"]
        inst = c.ok("place_family_instance", {"type_id": r["types"]["Bano 0.80"], "level_id": S["L1"], "point": [1, 0], "host_id": S["wall"], "document": S["proj"]})
        d = c.ok("inspect_element", {"element_id": inst["id"], "document": S["proj"]})
        assert 0.75 <= d["size_m"][0] <= 0.95, d["size_m"]
        w = c.ok("create_opening_family", {"kind": "window", "name": "VentanaMacro_mcp", "sizes": [{"width_m": 1.0, "height_m": 1.0}]})
        assert list(w["types"]) == ["1.00 x 1.00"], w["types"]
        c.fails("create_opening_family", {"kind": "door", "name": "PuertaMacro_mcp", "sizes": [{"width_m": 1, "height_m": 2}]}, contains="Ya existe")
        c.fails("create_opening_family", {"kind": "door", "name": "Dup_mcp", "sizes": [{"width_m": 1, "height_m": 2}, {"width_m": 1, "height_m": 2}]}, contains="repetido")
        assert [x for x in contexts() if "_mcp" in x and "casa_puerta" not in x] == [], "quedo una familia abierta: %s" % contexts()
    step("create_opening_family: puerta y ventana en una sola llamada", p_macro)

    t.close_all(c)
    if fails:
        print("\n%d FALLO(S): %s" % (len(fails), fails)); return 1
    print("\nTODO OK"); return 0


if __name__ == "__main__":
    sys.exit(main())
