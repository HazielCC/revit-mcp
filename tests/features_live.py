"""Prueba viva de los 6 puntos nuevos (capas, entrega, modelado, dry_run/verificacion, comparacion, perfiles).
Crea 1 proyecto temporal. Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def main():
    c = t.Client(timeout=200)
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    c.ok("create_project", {"path": os.path.join(t.TMP, "features.rvt"), "template": TEMPLATE})
    S = {}
    lv = lambda: t.items(c.ok("list_levels"))

    def nlev(): return len(lv())

    def p0():
        S["L1"] = sorted(lv(), key=lambda x: x["elevation_m"])[0]["id"]
        c.ok("create_wall_loop", {"level_id": S["L1"], "points": [[0, 0], [8, 0], [8, 6], [0, 6]], "height_m": 3.0})
    step("proyecto base", p0)

    def p6():
        n0 = nlev()
        r = c.ok("apply_profile", {"profile": "vivienda_basica", "dry_run": True})
        assert r["completed"] == 9, r
        assert nlev() == n0, "dry_run dejo niveles nuevos"
        assert c.ok("list_materials", {"query": "Tabique rojo"})["total"] == 0, "dry_run dejo materiales"
        r = c.ok("apply_profile", {"profile": "vivienda_basica"})
        assert r["completed"] == 9 and nlev() == n0 + 2, r
        assert c.ok("list_materials", {"query": "Tabique rojo"})["total"] == 1, "falta material"
    step("punto 6: apply_profile (dry_run y real)", p6)

    def p4():
        r = c.ok("create_wall", {"level_id": S["L1"], "start": [0, 8], "end": [4, 8], "dry_run": True})
        assert r["dry_run"] is True
        w = c.ok("create_wall", {"level_id": S["L1"], "start": [0, 8], "end": [4, 8], "height_m": 3.0, "wall_type": "Muro exterior 3 capas"})
        S["wall"] = w["id"]
        v = c.ok("verify_elements", {"element_ids": [S["wall"], 99999999]})
        assert v["elements"][0]["ok"] and not v["elements"][1]["ok"], v
    step("puntos 1 y 4: muro de 3 capas, dry_run y verify_elements", p4)

    def p1():
        pats = c.ok("list_fill_patterns", {"limit": 5})
        assert pats["total"] > 0
        c.ok("create_material", {"name": "Con hatch", "color": [10, 20, 30], "cut_pattern": pats["patterns"][0]["name"], "material_class": "Concrete"})
        tn = c.ok("create_text_note", {"view_id": next(v["id"] for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan"), "point": [1, 1], "text": "Aislante 40 mm"})
        assert tn["id"]
        c.fails("create_layered_type", {"name": "Sin nucleo", "layers": [{"material": "Yeso", "thickness_mm": 10, "function": "finish1"}]})
    step("punto 1: hatch en material, nota de texto, tipo sin nucleo rechazado", p1)

    def p3():
        L = sorted(lv(), key=lambda x: x["elevation_m"])
        S["L2"] = next(x["id"] for x in L if x["name"] == "Planta alta")
        r = c.ok("create_roof", {"level_id": S["L2"], "boundary": [[0, 0], [8, 0], [8, 6], [0, 6]], "slope_percent": 25})
        assert r["id"], r
        st = c.ok("create_stairs", {"base_level_id": S["L1"], "top_level_id": S["L2"], "start": [1, 1], "end": [1, 6], "width_m": 1.0})
        assert st["id"] and st["steps"] > 5, st
        cp = c.ok("copy_elements", {"element_ids": [S["wall"]], "dy_m": 2})
        S["copia"] = cp["new_ids"][0]
        c.ok("move_elements", {"element_ids": [S["copia"]], "dx_m": 1, "dz_m": 0})
        c.ok("rotate_elements", {"element_ids": [S["copia"]], "center": [0, 0], "angle_deg": 15})
        col = c.ok("create_column", {"level_id": S["L1"], "point": [2, 2]}); assert col["id"]
    step("punto 3: cubierta, escalera, copiar/mover/girar, columna", p3)

    def p5():
        c.ok("snapshot_model", {"name": "it_antes"})
        c.ok("delete_elements", {"element_ids": [S["copia"]], "confirm": True})
        w2 = c.ok("create_wall", {"level_id": S["L1"], "start": [0, -3], "end": [3, -3], "height_m": 3.0})
        r = c.ok("compare_snapshots", {"a": "it_antes"})
        assert r["summary"]["added"] >= 1 and r["summary"]["removed"] >= 1, r["summary"]
        rv = c.ok("review_model")
        for chk in ("unhosted_openings", "unnamed_rooms", "thin_walls", "views_not_on_sheets"):
            assert chk in rv["checks_run"], rv["checks_run"]
        assert not rv["check_errors"], rv["check_errors"]
    step("punto 5: snapshot/compare y chequeos nuevos de review_model", p5)

    def p2():
        sh = c.ok("create_sheet", {"number": "A-101", "name": "Cortes y plantas"})["id"]
        views = t.items(c.ok("list_views"))
        plan = next(v["id"] for v in views if v["type"] == "FloorPlan")
        sec = c.ok("create_section", {"level_id": S["L1"], "start": [-1, 3], "end": [9, 3], "height_m": 4, "depth_m": 3, "name": "Corte IT"})["id"]
        r = c.ok("layout_sheet", {"sheet_id": sh, "view_ids": [plan, sec], "columns": 2})
        assert len(r["placed"]) == 2, r
        for fmt, ids in (("pdf", [sh]), ("dwg", [plan]), ("ifc", None)):
            a = {"format": fmt, "name": "it_" + fmt}
            if ids: a["view_ids"] = ids
            r = c.ok("export_document", a)
            mine = [f for f in r["files"] if f["path"].lower().endswith("." + fmt)]
            assert mine and os.path.exists(mine[0]["path"]), r
            print("      %s -> %s (%d KB)" % (fmt, os.path.basename(mine[0]["path"]), mine[0]["size_kb"]))
            if fmt == "dwg": S["dwg"] = mine[0]["path"]
        ic = c.ok("import_cad", {"path": S["dwg"], "view_id": plan, "unit": "meter"})
        assert ic["id"]
    step("punto 2: layout_sheet, PDF/DWG/IFC e import_cad", p2)

    c.ok("close_project", {"confirm": True, "save": False})
    print("\nTODO OK" if not fails else "\n%d FALLO(S): %s" % (len(fails), fails))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
