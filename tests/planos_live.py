"""Prueba viva de los planos arquitectonicos: limites de habitacion, cotas en cadena, niveles N.P.T., contorno de losa, uniones, textos y planta girada.
Requiere Revit abierto SIN documentos. Trabaja en un proyecto temporal y lo cierra sin guardar. Uso: python tests/planos_live.py"""
import json, math, os, sys, time, traceback
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__))); import integration_live as t
sys.stdout.reconfigure(encoding="utf-8")
RTE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"


def main():
    c = t.Client(120); fails = []; S = {}
    if c.ok("get_context")["documents"]: sys.exit("Cierra antes los documentos abiertos.")
    def step(n, f):
        t0 = time.time()
        try: f(); print("  OK   %-62s %5.1fs" % (n, time.time()-t0), flush=True)
        except Exception as ex: fails.append(n); print("  FALLA %s\n        %s" % (n, str(ex)[:900])); os.environ.get("TRAZA") and traceback.print_exc()
    p = lambda i: {q["name"]: q.get("value") for q in next(v for v in c.ok("get_element_parameters", {"element_id": i}).values() if isinstance(v, list))}

    def base():
        c.ok("create_project", {"path": os.path.join(t.TMP, "planos.rvt"), "template": RTE})
        lv = sorted(t.items(c.ok("list_levels")), key=lambda q: q["elevation_m"]); S["L"], S["L2"] = lv[0]["id"], lv[1]["id"]; S["h"] = lv[1]["elevation_m"]; S["n2"] = lv[1]["name"]
        r = c.ok("create_wall_loop", {"level_id": S["L"], "points": [[0, 0], [8, 0], [8, 4], [0, 4]], "height_m": S["h"]}); S["w"] = r["wall_ids"]
        S["fl"] = c.ok("create_floor", {"level_id": S["L"], "boundary": [[0, 0], [8, 0], [8, 3], [0, 3]]})["id"]
        S["rf"] = c.ok("create_floor", {"level_id": S["L2"], "boundary": [[-.2, -.2], [8.2, -.2], [8.2, 4.2], [-.2, 4.2]]})["id"]
        S["pl"] = next(v["id"] for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan" and v["name"] == lv[0]["name"])
        S["sec"] = c.ok("create_section", {"level_id": S["L"], "start": [4, -1], "end": [4, 5], "height_m": 6, "depth_m": 5, "name": "Corte MCP", "scale": 50})["id"]
        S["e"] = c.ok("inspect_element", {"element_id": S["w"][0]})["size_m"][1]      # espesor del muro
    step("proyecto temporal con muros, losas y corte", base)

    def losa():
        r = c.ok("edit_floor_boundary", {"floor_id": S["fl"], "boundary": [[0, 0], [8, 0], [8, 4], [0, 4]]})
        t.check(abs(r["area_before_m2"]-24) < .01 and abs(r["area_m2"]-32) < .01, r)
        c.fails("edit_floor_boundary", {"floor_id": S["w"][0], "boundary": [[0, 0], [1, 0], [1, 1]]}, "no es un suelo")
        # suelo estructural: su boceto lleva la linea de direccion de luz (borrarla cerraba Revit)
        k = c.ok("create_floor", {"level_id": S["L"], "boundary": [[20, 0], [24, 0], [24, 3], [20, 3]]})["id"]; nom = next((q for q in p(k) if q in ("Estructura", "Structural")), None); t.check(nom, sorted(p(k)))
        c.ok("set_parameter", {"element_id": k, "name": nom, "value": 1}); r = c.ok("edit_floor_boundary", {"floor_id": k, "boundary": [[20, 4], [20, 0], [24, 0], [24, 4]]}); t.check(abs(r["area_m2"]-16) < .01, r)
        c.fails("edit_floor_boundary", {"floor_id": k, "boundary": [[20, 0], [24, 0], [24, 3]]}, "estructural")
        q = c.ok("create_floor", {"level_id": S["L"], "boundary": [[30, 0], [34, 0], [34, 3], [30, 3]]})["id"]; r = c.ok("edit_floor_boundary", {"floor_id": q, "boundary": [[30, 0], [34, 0], [34, 2], [32, 2], [32, 4], [30, 4]]}); t.check(abs(r["area_m2"]-12) < .01, r)
        r = c.ok("join_elements", {"element_id": S["rf"], "element_ids": S["w"]}); t.check(len(r["joined"]) == 4 and not r["skipped"], r)
        c.ok("join_elements", {"element_id": S["rf"], "element_ids": S["w"]})      # repetir no debe fallar
    step("contorno de losa y union con muros", losa)

    def cuartos():
        r = c.ok("create_room_separation", {"level_id": S["L"], "lines": [{"start": [5, 0], "end": [5, 4]}]}); t.check(len(r["ids"]) == 1, r)
        a = c.ok("create_room", {"level_id": S["L"], "point": [2, 2], "name": "Sala", "number": "101", "height_m": 2.4}); b = c.ok("create_room", {"level_id": S["L"], "point": [6.5, 2], "name": "Cocina", "number": "102", "height_m": 2.4})
        S["r"] = [a["id"], b["id"]]; ar = [c.ok("inspect_element", {"element_id": i})["area_m2"] for i in S["r"]]; e = S["e"]
        t.check(abs(ar[0]-(5-e/2)*(4-e)) < .02 and abs(ar[1]-(3-e/2)*(4-e)) < .02, (ar, e))
        ty = [q["name"] for q in t.items(c.ok("list_types", {"category": "RoomTags"}))]; print("        etiquetas:", ty)
        r = c.ok("tag_elements", {"view_id": S["pl"], "element_ids": S["r"], "points": [[2, 3], [6.5, 1]], **({"tag_type": next(q for q in ty if "Area" in q)} if any("Area" in q for q in ty) else {})}); t.check(len(r["tag_ids"]) == 2 and not r["skipped"], r)
        r = c.ok("tag_elements", {"view_id": S["sec"], "element_ids": S["r"][:1], "points": [[3, 2, 1.2]]}); t.check(len(r["tag_ids"]) == 1, r)
        c.ok("create_wall_loop", {"level_id": S["L2"], "points": [[0, 0], [4, 0], [4, 3], [0, 3]], "height_m": 2.5}); k = c.ok("create_room", {"level_id": S["L2"], "point": [1, 1], "name": "Alta", "height_m": 2.4})["id"]
        pl2 = next(v["id"] for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan" and v["name"] == S["n2"]); r = c.ok("tag_elements", {"view_id": pl2, "element_ids": [k], "points": [[3, 2]]}); t.check(len(r["tag_ids"]) == 1, r)
        c.fails("tag_elements", {"view_id": S["pl"], "element_ids": S["r"], "points": [[2, 3]]}, "un punto por elemento")
        c.fails("tag_elements", {"view_id": S["pl"], "element_ids": S["r"], "tag_type": "no existe"}, "Disponibles")
    step("limites, habitaciones y etiquetas en planta y corte", cuartos)

    def cotas():
        e = S["e"]/2
        r = c.ok("create_dimension_chain", {"view_id": S["pl"], "axis": "x", "at": [-e, e, 8-e, 8+e], "line_at": -1.2, "text_mm": 2}); t.check([round(q, 3) for q in r["values_m"]] == [round(2*e, 3), round(8-2*e, 3), round(2*e, 3)] and r["lifted"] == 2, r)
        r = c.ok("create_dimension_chain", {"view_id": S["pl"], "axis": "y", "at": [e, 4-e], "line_at": 9.2}); t.check(abs(r["values_m"][0]-(4-2*e)) < .002, r)
        r = c.ok("create_dimension_chain", {"view_id": S["sec"], "axis": "z", "at": [0, S["h"]], "line_at": 5}); t.check(abs(r["values_m"][0]-S["h"]) < .002 and "nivel" in r["references"][0], r)
        c.fails("create_dimension_chain", {"view_id": S["pl"], "axis": "x", "at": [0.5, 2.5], "line_at": -1}, "Lo mas cercano"); c.fails("create_dimension_chain", {"view_id": S["pl"], "axis": "z", "at": [0, 1], "line_at": -1}, "de frente")
        n = len(t.items(c.ok("get_elements_by_category", {"category": "Dimensions"}))); c.ok("create_dimension_chain", {"view_id": S["pl"], "axis": "x", "at": [e, 8-e], "line_at": 5, "dry_run": True}); t.check(len(t.items(c.ok("get_elements_by_category", {"category": "Dimensions"}))) == n, "dry_run dejo cotas")
    step("cotas en cadena en planta y corte", cotas)

    def niveles():
        r = c.ok("create_spot_elevation", {"view_id": S["pl"], "points": [[2, 1]], "text_mm": 2}); t.check(abs(r["spots"][0]["elevation_m"]) < .002, r)
        r = c.ok("create_spot_elevation", {"view_id": S["sec"], "points": [[2, 0], [2, S["h"]]]}); t.check([round(q["elevation_m"], 2) for q in r["spots"]] == [0, round(S["h"], 2)], r)
        r = c.ok("create_spot_elevation", {"view_id": S["sec"], "points": [[-1.2, 0], [-1.2, S["h"]]], "on_levels": True, "prefix": "Nivel "}); t.check([round(q["elevation_m"], 2) for q in r["spots"]] == [0, round(S["h"], 2)] and "nivel" in r["spots"][0]["host"], r)
        c.fails("create_spot_elevation", {"view_id": S["sec"], "points": [[0, 1.3]], "on_levels": True}, "no hay un nivel")
        r = c.ok("set_level_extents", {"view_id": S["sec"], "from_m": -1.5, "to_m": 6, "symbol": "left"}); t.check(len(r["levels"]) >= 2, r); c.fails("set_level_extents", {"view_id": S["pl"], "from_m": 0, "to_m": 5}, "cortes y alzados")
        c.ok("set_elements_graphics", {"view_id": S["sec"], "element_ids": S["w"]+[S["fl"], S["rf"]], "cut_fill": [150, 150, 150]}); f = os.path.join(t.TMP, "corte.png"); c.ok("export_view_image", {"view_id": S["sec"], "save_to": f}); print("        imagen:", f)
        f = os.path.join(t.TMP, "nivel.rfa"); fam = next(q["family"] for q in t.items(c.ok("list_types", {"category": "LevelHeads"}))); r = c.ok("extract_family", {"family": fam, "path": f}); t.check(os.path.isfile(f) and len(c.ok("get_context")["documents"]) == 1, r)
        c.fails("extract_family", {"family": fam, "path": f}, "Ya existe"); c.fails("extract_family", {"family": "no existe", "path": f+"x.rfa"}, "ninguna familia")
        c.fails("create_spot_elevation", {"view_id": S["pl"], "points": [[50, 50]]}, "no hay cara superior")
    step("niveles N.P.T. en planta y corte", niveles)

    def girada():
        v = c.ok("duplicate_view", {"view_id": S["pl"], "name": "Girada"})["id"]
        c.ok("configure_view", {"view_id": v, "scale": 50, "crop": [-1, -1, 9, 3], "rotate_deg": 90})
        h = c.ok("create_sheet", {"number": "A-9", "name": "x"})["id"]; r = c.ok("place_view_on_sheet", {"sheet_id": h, "view_id": v, "point_mm": [200, 200], "show_title": False}); w, a = r["size_mm"]
        f = os.path.join(t.TMP, "girada.png"); c.ok("export_view_image", {"view_id": h, "fit": "view", "save_to": f}); print("        imagen:", f); t.check(a > w and 190 < a < 280 and 70 < w < 180, r)
        c.ok("configure_view", {"view_id": v, "crop": [-1, -1, 9, 3], "rotate_deg": 90}); c.fails("configure_view", {"view_id": S["sec"], "rotate_deg": 90}, "solo se admite en plantas")
        r = c.ok("tag_elements", {"view_id": v, "element_ids": S["r"], "points": [[2, 2], [6.5, 2]]}); t.check(len(r["tag_ids"]) == 2, r)
        i = c.ok("create_text_note", {"view_id": h, "point": [.05, .05], "text": "altura 2.13 m"})["id"]
        t.check(c.ok("replace_text", {"view_id": h, "find": "2.13", "replace": "2.03"})["notes"][0]["after"] == "altura 2.03 m", "no cambio"); c.fails("replace_text", {"view_id": h, "find": "9.99", "replace": "1"}, "Ninguna nota")
    step("planta girada en lamina y correccion de textos", girada)

    def tabla():
        f = [q for q in c.ok("list_schedule_fields", {"category": "Rooms"})["fields"]]; g = lambda *k: next(q for q in f if q in k)
        no, nu, ar = g("Name", "Nombre"), g("Number", "Número"), g("Area", "Área")
        r = c.ok("create_schedule", {"category": "Rooms", "name": "Cuadro de áreas", "fields": [nu, no, ar], "headings": ["No.", "Espacio", "Área"], "widths_mm": [15, 40, 25], "sort_by": nu, "totals": [ar], "text_mm": 2, "metric_decimals": 2})
        d = c.ok("get_schedule_data", {"view_id": r["id"]}); t.check(any("Total" in "".join(q) for q in d["rows"]) and any(" m²" in q and "." in q for q in d["rows"][-1]) and "Espacio" in json.dumps(d, ensure_ascii=False), d)
        c.fails("create_schedule", {"category": "Rooms", "fields": [no], "headings": ["a", "b"]}, "un valor por campo")
    step("tabla de areas con encabezados, anchos y total", tabla)
    print("\n" + ("FALLARON: " + ", ".join(fails) if fails else "TODO OK"))
    if "--abierto" not in sys.argv: print(c.call("close_project", {"confirm": True, "save": False})[1][:80])
    c.p.kill(); return 1 if fails else 0


if __name__ == "__main__": sys.exit(main())
