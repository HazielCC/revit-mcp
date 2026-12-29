"""Prueba viva de las herramientas electricas y del encuadre con caja de referencia. Requiere Revit abierto SIN documentos.
Crea 1 proyecto y 14 familias temporales. Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
KINDS = {"downlight": 9, "pendant": 9, "ceiling_light": 18, "strip_light": 10, "wall_light": 9, "exhaust_fan": 25, "receptacle": 180, "receptacle_gfci": 180,
         "receptacle_double": 360, "receptacle_220": 5000, "switch": None, "switch_3way": None, "ac_unit": 1200, "panel": None}
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def main():
    c = t.Client(timeout=200)
    err, text, _ = c.call("get_context")
    if err or json.loads(text)["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    c.ok("create_project", {"path": os.path.join(t.TMP, "electrico.rvt"), "template": TEMPLATE})
    S = {"fam": {}, "id": {}}
    S["L"] = sorted(t.items(c.ok("list_levels")), key=lambda x: x["elevation_m"])[0]["id"]

    def familias():
        malas = []
        for k, va in KINDS.items():
            p = os.path.join(t.TMP, "elec_%s.rfa" % k)
            a = {"path": p, "kind": k, "drop_m": 2.4 if k in ("downlight", "pendant", "ceiling_light", "strip_light", "exhaust_fan") else 0}
            if va is not None: a["load_va"] = va
            err, text, _ = c.call("create_electrical_family", a)
            if err: malas.append("%s: %s" % (k, text[:200])); continue
            r = json.loads(text)
            if r.get("warnings"): malas.append("%s: %s" % (k, r["warnings"]))
            S["fam"][k] = c.ok("load_family", {"path": p})
        t.check(not malas, " | ".join(malas))
        c.fails("create_electrical_family", {"path": os.path.join(t.TMP, "elec_switch.rfa"), "kind": "switch"}, "Ya existe")
    step("las 14 familias se crean con carga, tension y polos, y se cargan", familias)

    def colocar():
        for n, k in enumerate(S["fam"]):
            r = S["fam"][k]; ty = r["types"][0]
            z = 2.4 if k in ("downlight", "pendant", "ceiling_light", "strip_light", "exhaust_fan") else 1.2
            i = c.ok("place_family_instance", {"type_id": ty["id"] if isinstance(ty, dict) else ty, "level_id": S["L"], "point": [n * 1.0, 0], "elevation_m": z})
            t.check(abs(i["location_m"][2] - z) < 0.005, "%s quedo a %s m" % (k, i["location_m"][2]))
            S["id"][k] = i["id"]
    step("se colocan a su altura sin anfitrion", colocar)

    def sin_tablero():
        c.fails("create_circuit", {"element_ids": [S["id"]["switch"]]}, "no tiene conector")
        c.fails("create_circuit", {"element_ids": [S["id"]["receptacle"]], "panel_id": S["id"]["panel"]}, "setup_panel")
        t.check(c.ok("list_circuits")["total"] == 0, "un circuito fallido quedo a medias")
        c.fails("create_panel_schedule", {"panel_id": S["id"]["receptacle"]}, "no es un tablero")
    step("errores claros y nada a medias", sin_tablero)

    def circuitos():
        r = c.ok("setup_panel", {"panel_id": S["id"]["panel"], "name": "TD-1", "slots": 20, "main_a": 60})
        t.check(r["name"] == "TD-1" and not r.get("warnings"), str(r))
        luz = c.ok("create_circuit", {"element_ids": [S["id"][k] for k in ("downlight", "pendant", "ceiling_light", "strip_light", "wall_light", "exhaust_fan")], "panel_id": S["id"]["panel"], "rating_a": 15, "name": "Alumbrado"})
        t.check(abs(luz["load_va"] - 80) < 0.5 and luz["poles"] == 1 and abs(luz["rating_a"] - 15) < 0.01 and luz["panel"] == "TD-1" and luz["name"] == "Alumbrado", str(luz))
        con = c.ok("create_circuit", {"element_ids": [S["id"][k] for k in ("receptacle", "receptacle_gfci", "receptacle_double")], "panel_id": S["id"]["panel"], "rating_a": 20, "name": "Contactos"})
        t.check(abs(con["load_va"] - 720) < 0.5 and abs(con["voltage"] - 127) < 0.5, str(con))
        for k, va, a in (("receptacle_220", 5000, 30), ("ac_unit", 1200, 15)):
            q = c.ok("create_circuit", {"element_ids": [S["id"][k]], "panel_id": S["id"]["panel"], "rating_a": a, "name": k})
            t.check(q["poles"] == 2 and abs(q["voltage"] - 220) < 0.5 and abs(q["load_va"] - va) < 1 and abs(q["load_a_va"] - va / 2) < 1 and abs(q["load_b_va"] - va / 2) < 1, str(q))
        r = c.ok("list_circuits", {"panel_id": S["id"]["panel"]})
        t.check(r["total"] == 4 and abs(r["load_va"] - 7000) < 2 and abs(r["load_a_va"] + r["load_b_va"] - 7000) < 2, str(r)[:600])
        c.fails("create_circuit", {"element_ids": [S["id"]["receptacle"]]}, "ya pertenece")
    step("tablero, circuitos de 1 y 2 polos, cargas y fases", circuitos)

    def mezcla():
        a = [c.ok("place_family_instance", {"type_id": S["fam"][k]["types"][0]["id"], "level_id": S["L"], "point": [n, 3], "elevation_m": 1})["id"] for n, k in enumerate(("receptacle", "ac_unit"))]
        err, text, _ = c.call("create_circuit", {"element_ids": a})
        t.check(err and c.ok("list_circuits")["total"] == 4, "127 V y 220 V en el mismo circuito: %s" % text[:200])
        c.ok("delete_elements", {"element_ids": a, "confirm": True})
    step("no mezcla 127 y 220 V", mezcla)

    def dibujo():
        r = c.ok("create_panel_schedule", {"panel_id": S["id"]["panel"], "name": "Cuadro TD-1"}); t.check(r["name"] == "Cuadro TD-1", str(r))
        v = c.ok("create_drafting_view", {"name": "Unifilar"}); S["dib"] = v["id"]; t.check(v["scale"] == 1, str(v))
        r = c.ok("draw_detail_lines", {"view_id": v["id"], "curves": [{"start": [0, 0], "end": [0.1, 0]}, {"start": [0.1, 0], "mid": [0.11, 0.01], "end": [0.12, 0]}, {"center": [0.2, 0], "radius_m": 0.01}]})
        t.check(r["count"] == 4, str(r))
        c.fails("draw_detail_lines", {"view_id": v["id"], "curves": [{"start": [0, 0], "end": [1, 0]}], "line_style": "NoExiste"}, "Disponibles")
        c.ok("create_text_note", {"view_id": v["id"], "point": [0.05, 0.01], "text": "TD-1"})
    step("cuadro de tablero, vista de dibujo y lineas", dibujo)

    def laminas():
        p = os.path.join(t.TMP, "caj_tabloide.rfa"); c.ok("create_titleblock_family", {"path": p, "width_mm": 432, "height_mm": 279, "border_mm": 5}); c.ok("load_family", {"path": p})
        h = c.ok("create_sheet", {"number": "E-90", "name": "Prueba", "title_block": "caj_tabloide"})["id"]; S["h"] = h
        plan = next(v for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan" and v.get("level_id", S["L"]) == S["L"])
        v = c.ok("duplicate_view", {"view_id": plan["id"], "name": "Planta electrica"})["id"]
        r = c.ok("configure_view", {"view_id": v, "scale": 50, "crop": [-1, -1, 14, 4], "discipline": "electrical", "hide_categories": ["LightingDevices"]})
        t.check(r["scale"] == 50 and r["discipline"] == "Electrical", str(r))
        c.ok("create_text_note", {"view_id": v, "point": [2, 2], "text": "NORTE", "size_mm": 2, "bold": True, "align": "center", "rotation_deg": -90})
        r = c.ok("place_view_on_sheet", {"sheet_id": h, "view_id": v, "point_mm": [120, 140], "rotation": "counterclockwise", "show_title": False})
        t.check(r["size_mm"][1] > r["size_mm"][0], "la vista no giro: %s" % r)
        cu = next(x["id"] for x in t.items(c.ok("list_views")) if x["name"] == "Cuadro TD-1"); r = c.ok("place_view_on_sheet", {"sheet_id": h, "view_id": cu, "point_mm": [220, 260]}); t.check(r.get("kind") == "cuadro de tablero", str(r))
        c.ok("create_text_note", {"view_id": h, "point": [0.02, 0.265], "text": "Texto de 100 mm de ancho que se parte en varios renglones para comprobar width_mm en la lamina", "size_mm": 2.5, "width_mm": 60})
    step("cajetin, vista preparada y girada, cuadro y textos en lamina", laminas)

    def haz():      # el haz de luz de la luminaria no es un objeto: un tubo que lo cruza no choca; uno que cruza el foco, si
        x, y, z = c.ok("inspect_element", {"element_id": S["id"]["downlight"]})["location_m"]; ch = lambda: c.ok("check_clashes", {"category_a": "PipeCurves", "category_b": "LightingFixtures", "min_volume_m3": 1e-7})
        tubo = lambda dx: c.ok("create_pipe", {"level_id": S["L"], "start": [x + dx, y - .3], "end": [x + dx, y + .3], "start_elevation_m": 2.42, "end_elevation_m": 2.42, "diameter_mm": 20})
        tubo(.2); r = ch(); t.check(r["clashes_found"] == 0, "conto el haz de luz: %s" % r)
        tubo(0); r = ch(); t.check(r["clashes_found"] == 1, "no vio el choque con el foco: %s" % r)
    step("los choques no cuentan el haz de luz", haz)

    def imagenes():
        plan = next(v for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan" and v.get("level_id", S["L"]) == S["L"])
        for n, a in (("planta", {"view_id": plan["id"], "focus_ids": list(S["id"].values())}), ("unifilar", {"view_id": S["dib"]}), ("lamina", {"view_id": S["h"], "fit": "view"})):
            p = os.path.join(t.TMP, "elec_%s.png" % n); c.ok("export_view_image", dict(a, save_to=p)); print("      ver " + p)
    step("imagenes para revisar a ojo", imagenes)
    print("\n%d FALLO(S)" % len(fails) if fails else "\nTODO OK")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
