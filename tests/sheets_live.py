"""Prueba viva de cajetines, tablas, alzados y cotas (1 proyecto temporal). Despues: cerrar Revit y clean_recent.py."""
import base64, json, os, sys, time, shutil
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TB = r"C:\ProgramData\Autodesk\RVT 2025\Libraries\English\US\Structural Precast\Title Blocks\Solid Slab - A3.rfa"
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:700]))


def main():
    c = t.Client()
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    t.new_project(c, "hojas"); L = t.level_id(c); S = {}
    c.ok("create_wall_loop", {"level_id": L, "points": [[0, 0], [6, 0], [6, 4], [0, 4]], "height_m": 3})
    walls = c.ok("get_elements_by_category", {"category": "Muros"})["elements"]
    plan = [v for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan"][0]["id"]
    nviews = lambda: len(t.items(c.ok("list_views")))

    def campos():
        n0 = nviews()
        c.ok("create_level", {"elevation_m": 20, "name": "Nivel temporal"})
        r = c.ok("list_schedule_fields", {"category": "Muros"}); print("      %d campos, ej.:" % r["count"], r["fields"][:12])
        t.check(r["count"] > 5, "pocos campos"); S["fields"] = r["fields"]
        t.check(nviews() == n0, "list_schedule_fields no debe dejar tablas")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check("Nivel temporal" not in json.dumps(c.ok("list_levels")), "el undo debe seguir funcionando tras list_schedule_fields")
        c.fails("list_schedule_fields", {"category": "Inventada"})
    step("list_schedule_fields (sin efectos; el undo sigue valido)", campos)

    def pick(*words):
        for f in S["fields"]:
            if any(f.lower().startswith(w) for w in words):
                return f
        return None

    def tabla():
        ft, fl, fa = pick("tipo", "familia y tipo", "type"), pick("longitud", "length"), pick("area", "área")
        fields = [x for x in (ft, fl, fa) if x]; print("      campos elegidos:", fields)
        t.check(len(fields) >= 2, "no encontre campos")
        n0 = nviews()
        r = c.ok("create_schedule", {"category": "Muros", "name": "Muros MCP", "fields": fields, "sort_by": fields[0], "itemized": True}); S["sch"] = r["id"]
        print("      tabla:", r["rows"], "filas x", r["columns"], "col")
        d = c.ok("get_schedule_data", {"view_id": S["sch"]}); print("      cabecera:", d["header"][:2], "| filas:", d["rows"][:5])
        t.check(d["total_rows"] >= 4, "deberia listar los 4 muros")
        t.check(any(any(ch.isdigit() for ch in cell) for row in d["rows"] for cell in row), "sin cifras")
        r2 = c.ok("create_schedule", {"category": "Muros", "name": "Filtrada", "fields": fields, "filters": [{"field": fields[0], "op": "contains", "value": "ZZZ_NO_EXISTE"}]})
        t.check(c.ok("get_schedule_data", {"view_id": r2["id"]})["total_rows"] < d["total_rows"], "el filtro debe reducir filas")
        c.fails("create_schedule", {"category": "Muros", "name": "Muros MCP", "fields": fields}, "Ya existe")
        c.fails("create_schedule", {"category": "Muros", "fields": ["Campo Que No Existe"]}, "Campo desconocido")
        c.fails("create_schedule", {"category": "Muros", "fields": fields, "sort_by": "otro"}, "sort_by")
        c.fails("create_schedule", {"category": "Muros", "fields": fields, "filters": [{"field": fields[0], "op": "raro", "value": "x"}]}, "op de filtro")
        c.fails("get_schedule_data", {"view_id": plan}, "tabla")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(nviews() == n0 + 1, "un undo revierte la ultima tabla (la filtrada)")
    step("create_schedule + get_schedule_data (orden, filtro, errores)", tabla)

    def cajetin():
        r = c.ok("list_types", {"category": "TitleBlocks"}); print("      cajetines iniciales:", r["total"])
        c.fails("create_sheet", {"number": "X-0", "name": "Sin cajetin cargado", "title_block": "A3"} if r["total"] == 0 else {"number": "X-0", "name": "x", "title_block": "NoExiste"}, "")
        l = c.ok("load_family", {"path": TB}); print("      cargado:", l["name"], l["category"])
        sh = c.ok("create_sheet", {"number": "H-1", "name": "Con cajetin", "title_block": "A3"}); S["sheet"] = sh["id"]
        vp = c.ok("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": plan, "point_mm": [200, 150]}); print("      viewport:", vp["size_mm"], vp.get("note"))
        sec = c.ok("create_section", {"level_id": L, "start": [-1, 2], "end": [7, 2], "name": "Corte limites"})["id"]
        c.fails("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": sec, "point_mm": [99999, 5]}, "fuera")
        c.fails("create_sheet", {"number": "H-2", "name": "x", "title_block": "NoExiste"}, "NoExiste")
        sc = c.ok("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": S["sch"], "point_mm": [20, 250]}); print("      tabla en lamina:", sc)
        t.check(sc.get("kind") == "tabla", str(sc))
        c.fails("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": S["sch"]}, "ya esta")
        img = c.rpc("tools/call", {"name": "export_view_image", "arguments": {"view_id": S["sheet"], "pixel_size": 1400}})["result"]
        kinds = [b["type"] for b in img["content"]]; t.check("image" in kinds, img["content"][0].get("text", "")[:200])
        out = os.path.join(os.environ["TEMP"], "claude", "s", "694588399298", "scratchpad", "lamina_prueba.png")
        open(out, "wb").write(base64.b64decode(img["content"][kinds.index("image")]["data"])); print("      imagen:", out)
    step("cajetin: cargar, crear lamina, colocar vista y tabla", cajetin)

    def alzados():
        n0 = nviews()
        r = c.ok("create_elevation", {"level_id": L, "point": [3, 2], "count": 4, "scale": 50, "name_prefix": "Alzado MCP"}); print("      alzados:", r["views"])
        t.check(len(r["views"]) == 4 and nviews() == n0 + 4, "4 vistas")
        S["elev"] = r["views"][0]["id"]
        img = c.rpc("tools/call", {"name": "export_view_image", "arguments": {"view_id": S["elev"], "pixel_size": 1000}})["result"]
        kinds = [b["type"] for b in img["content"]]; t.check("image" in kinds, "sin imagen del alzado")
        open(os.path.join(os.environ["TEMP"], "claude", "s", "694588399298", "scratchpad", "alzado_prueba.png"), "wb").write(base64.b64decode(img["content"][kinds.index("image")]["data"]))
        c.fails("create_elevation", {"level_id": plan, "point": [0, 0]}, "nivel")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(nviews() == n0, "un undo revierte los 4 alzados")
    step("create_elevation x4 (+ imagen, un solo undo)", alzados)

    def cotas():
        ws = {w["id"]: c.ok("inspect_element", {"element_id": w["id"]}) for w in walls}
        pair = next((a, b) for a in ws for b in ws if a < b and abs(ws[a]["start_m"][1] - ws[b]["start_m"][1]) > 3.5 and abs(ws[a]["start_m"][1] - ws[a]["end_m"][1]) < 0.01 and abs(ws[b]["start_m"][1] - ws[b]["end_m"][1]) < 0.01)
        r = c.ok("create_dimension", {"view_id": plan, "element_a": pair[0], "element_b": pair[1]}); print("      cota:", r)
        t.check(abs(r["value_m"] - 3.8) < 0.05, "cara a cara 3.8 m (interiores) -> %s" % r["value_m"])
        c.fails("create_dimension", {"view_id": plan, "element_a": pair[0], "element_b": pair[0]}, "")
        other = next(w for w in ws if w not in pair and abs(ws[w]["start_m"][1] - ws[w]["end_m"][1]) > 1)
        c.fails("create_dimension", {"view_id": plan, "element_a": pair[0], "element_b": other}, "paralelos")
        c.fails("create_dimension", {"view_id": S["sch"], "element_a": pair[0], "element_b": pair[1]}, "planta")
    step("create_dimension entre muros paralelos", cotas)

    def revision():
        r = c.ok("review_model"); print("      hallazgos:", {f["check"]: f["count"] for f in r["findings"]}); t.check(not r["check_errors"], str(r["check_errors"]))
    step("review_model sigue sano", revision)

    t.close_all(c); time.sleep(5)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
