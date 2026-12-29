"""Prueba viva de documentacion (1 proyecto temporal). Despues: cerrar Revit y python tests/clean_recent.py."""
import base64, json, os, sys, time, shutil
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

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
    t.new_project(c, "docs"); L = t.level_id(c); S = {}
    c.ok("create_wall_loop", {"level_id": L, "points": [[0, 0], [6, 0], [6, 4], [0, 4]], "height_m": 3})
    c.ok("create_floor", {"level_id": L, "boundary": [[0, 0], [6, 0], [6, 4], [0, 4]]})
    c.ok("create_room", {"level_id": L, "point": [3, 2], "name": "Sala", "number": "101"})
    walls = c.ok("get_elements_by_category", {"category": "Muros"})["elements"]

    def tipos():
        r = c.ok("list_types", {"category": "Muros"}); print("      tipos de muro:", [(x["name"], x["id"]) for x in r["types"]][:4], "total", r["total"])
        t.check(r["total"] >= 1, "debe haber tipos"); S["wt"] = r["types"][0]["id"]
        r2 = c.ok("list_types", {"category": "Walls", "name_contains": r["types"][0]["name"][:4]}); t.check(r2["total"] >= 1, "filtro")
        c.fails("list_types", {"category": "Inventada"})
        ps = c.ok("get_element_parameters", {"element_id": S["wt"]}); items = ps["parameters"]
        print("      claves de parametro:", list(items[0].keys()), "| n =", len(items))
        cand = [x for x in items if x.get("type") == "String" and not x.get("read_only") and x["name"].lower().startswith(("comentarios", "comments", "descrip"))]
        print("      candidatos de texto:", [x["name"] for x in cand][:5]); S["cand"] = cand
    step("list_types + parametros de un tipo de muro", tipos)

    def param_tipo():
        t.check(S["cand"], "no hay parametro de texto editable en el tipo")
        nm = S["cand"][0]["name"]
        r = c.ok("set_parameter", {"element_id": S["wt"], "name": nm, "value": "Prueba MCP"})
        t.check(r.get("new_value") in ("Prueba MCP", None) or "Prueba" in json.dumps(r), str(r))
        ps = c.ok("get_element_parameters", {"element_id": S["wt"]})["parameters"]
        t.check([x for x in ps if x["name"] == nm][0]["value"] == "Prueba MCP", "no se guardo en el tipo")
        c.ok("undo_last_action"); time.sleep(2.5)
        ps = c.ok("get_element_parameters", {"element_id": S["wt"]})["parameters"]
        t.check([x for x in ps if x["name"] == nm][0]["value"] != "Prueba MCP", "undo del parametro de tipo")
    step("set_parameter sobre un TIPO + undo", param_tipo)

    def laminas():
        sh = c.ok("create_sheet", {"number": "T-1", "name": "Prueba"}); S["sheet"] = sh["id"]
        views = t.items(c.ok("list_views")); plan = [v for v in views if v["type"] == "FloorPlan"]; print("      plantas:", [(v["name"], v["id"]) for v in plan][:3])
        S["plan"] = plan[0]["id"]
        r = c.ok("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": S["plan"], "point_mm": [300, 250]}); print("      viewport:", r)
        t.check(r["size_mm"][0] > 10, "tamano del viewport")
        c.fails("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": S["plan"]}, "no se puede colocar")
        c.fails("place_view_on_sheet", {"sheet_id": S["plan"], "view_id": S["plan"]}, "lamina")
        c.fails("place_view_on_sheet", {"sheet_id": S["sheet"], "view_id": 999999999})
    step("place_view_on_sheet (y rechazos)", laminas)

    def seccion():
        r = c.ok("create_section", {"level_id": L, "start": [-1, 2], "end": [7, 2], "name": "Corte MCP", "height_m": 3.5, "depth_m": 3}); S["sec"] = r["id"]
        c.fails("create_section", {"level_id": L, "start": [-1, 2], "end": [7, 2], "name": "Corte MCP"}, "Ya existe")
        c.fails("create_section", {"level_id": L, "start": [0, 0], "end": [0.01, 0]}, "corta")
        sh2 = c.ok("create_sheet", {"number": "T-2", "name": "Cortes"})["id"]
        c.ok("place_view_on_sheet", {"sheet_id": sh2, "view_id": S["sec"]})
        img = c.rpc("tools/call", {"name": "export_view_image", "arguments": {"view_id": S["sec"], "pixel_size": 1200}})["result"]
        kinds = [b["type"] for b in img["content"]]; t.check("image" in kinds, "sin imagen de la seccion: %s" % img["content"][0].get("text", "")[:200])
        out = os.path.join(os.environ["TEMP"], "claude", "s", "694588399298", "scratchpad", "seccion_prueba.png")
        os.makedirs(os.path.dirname(out), exist_ok=True)
        open(out, "wb").write(base64.b64decode(img["content"][kinds.index("image")]["data"])); print("      imagen:", out)
    step("create_section + colocarla + verla", seccion)

    def etiquetas():
        room = c.ok("get_elements_by_category", {"category": "Habitaciones"})["elements"][0]["id"]
        r = c.ok("tag_elements", {"view_id": S["plan"], "element_ids": [room]}); print("      etiquetas habitacion:", r)
        t.check(r["tagged"] == [room], str(r))
        try:
            r2 = c.ok("tag_elements", {"view_id": S["plan"], "element_ids": [w["id"] for w in walls[:2]]}); print("      etiquetas de muro:", r2["tagged"], r2["skipped"])
        except AssertionError as e:
            print("      muros sin etiqueta (esperable si falta la familia):", str(e)[:200])
        c.fails("tag_elements", {"view_id": S["plan"], "element_ids": [999999999]}, "No se etiqueto")
    step("tag_elements (habitacion y muros)", etiquetas)

    def distancia():
        ws = {w["id"]: c.ok("inspect_element", {"element_id": w["id"]}) for w in walls}
        pair = None
        for a in ws:
            for b in ws:
                if a < b and abs(ws[a]["start_m"][1] - ws[b]["start_m"][1]) > 3.5 and abs(ws[a]["start_m"][1] - ws[a]["end_m"][1]) < 0.01 and abs(ws[b]["start_m"][1] - ws[b]["end_m"][1]) < 0.01:
                    pair = (a, b)
        t.check(pair, "no encontre los dos muros paralelos")
        r = c.ok("measure_distance", {"element_a": pair[0], "element_b": pair[1]}); print("      distancia:", {k: r[k] for k in ("bbox_gap_m", "center_distance_m", "axis_distance_m")})
        t.check(abs(r["axis_distance_m"] - 4.0) < 0.05, "eje a eje 4 m")
        t.check(abs(r["horizontal_gap_m"] - 3.8) < 0.1, "hueco libre 3.8 m")
        c.fails("measure_distance", {"element_a": pair[0], "element_b": 999999999})
    step("measure_distance entre muros paralelos (4 m)", distancia)

    def csv():
        r = c.ok("export_quantities_csv", {"category": "Muros", "group_by": "type"}); print("      csv:", r["path"])
        txt = open(r["path"], encoding="utf-8-sig").read(); print("      " + txt.replace("\n", "\n      ").strip())
        t.check(txt.startswith("grupo;cantidad") and ";4;" in txt, "contenido")
        c.fails("export_quantities_csv", {"category": "Muros", "path": r["path"]}, "no se sobrescribe")
        c.fails("export_quantities_csv", {"category": "Muros", "path": "relativo.csv"}, "absoluta")
        c.fails("export_quantities_csv", {"category": "Muros", "path": r["path"].replace(".csv", ".txt")}, ".csv")
        os.remove(r["path"])
    step("export_quantities_csv (contenido, no sobrescribe, rutas)", csv)

    def batch():
        n0 = len(t.items(c.ok("list_views")))
        c.ok("batch_execute", {"operations": [{"tool": "create_section", "arguments": {"level_id": L, "start": [0, 1], "end": [6, 1], "name": "B1"}},
                                              {"tool": "create_section", "arguments": {"level_id": L, "start": [0, 3], "end": [6, 3], "name": "B2"}}]})
        t.check(len(t.items(c.ok("list_views"))) == n0 + 2, "2 secciones")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(len(t.items(c.ok("list_views"))) == n0, "un undo revierte ambas secciones")
    step("create_section x2 en batch + un solo undo", batch)

    def revision():
        r = c.ok("review_model"); print("      hallazgos:", {f["check"]: f["count"] for f in r["findings"]}); t.check(not r["check_errors"], str(r["check_errors"]))
    step("review_model sigue sano", revision)

    t.close_all(c); time.sleep(5)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
