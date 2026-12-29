"""Prueba viva: route_pipe, connect_branch, rejillas+cotas, parametros de proyecto, vinculos, vistas/plantillas.
1 proyecto principal + 1 proyecto a vincular (temporales). Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys, time, shutil
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\Plumbing-Default_Metric.rte"
WC = os.path.join(os.environ.get("REVIT_MCP_DOWNLOADS", r"C:\Users\Public\Downloads"), "Sanitary_Toilets_Gala_EMMA-BTW-WC-pan-60x36-cm.rfa")
KO = os.path.join(os.environ.get("REVIT_MCP_DOWNLOADS", r"C:\Users\Public\Downloads"), "Toilet-Floor_Mount-KOHLER-Cimarron-K-3619.rfa")
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def main():
    c = t.Client()
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    # proyecto a vincular (se crea primero, se guarda y se cierra)
    link_path = os.path.join(t.TMP, "para_vincular.rvt")
    c.ok("create_project", {"path": link_path, "template": TEMPLATE})
    lv0 = t.items(c.ok("list_levels"))[0]["id"]
    c.ok("create_wall_loop", {"level_id": lv0, "points": [[0, 0], [2, 0], [2, 2]], "closed": False})
    c.ok("close_project", {"confirm": True, "save": True}); time.sleep(6)
    c.ok("create_project", {"path": os.path.join(t.TMP, "extras.rvt"), "template": TEMPLATE})
    lv = t.items(c.ok("list_levels")); L = next((x["id"] for x in lv if x["name"].lower().endswith("1")), lv[0]["id"]); S = {}
    c.ok("create_wall_loop", {"level_id": L, "points": [[0, 0], [8, 0], [8, 6], [0, 6]], "height_m": 2.8})
    floor = c.ok("create_floor", {"level_id": L, "boundary": [[0, 0], [8, 0], [8, 6], [0, 6]]})["id"]
    plan = next(v["id"] for v in t.items(c.ok("list_views")) if v["name"] == "1 - Plumbing")
    npipes = lambda: c.ok("get_quantities", {"category": "PipeCurves", "group_by": "none"})["groups"]
    cnt = lambda: (npipes() or [{"count": 0}])[0]["count"]

    def stack(x, y, z0, z1):
        r = c.ok("create_pipe", {"level_id": L, "start": [x, y], "end": [x, y], "start_elevation_m": z0, "end_elevation_m": z1, "diameter_mm": 100})
        cs = c.ok("list_connectors", {"element_id": r["id"]})["connectors"]
        top = max(range(len(cs)), key=lambda i: cs[i]["origin_m"][2])
        return r["id"], top, cs[top]

    def ruteo_natural():
        S["wc_t"] = c.ok("load_family", {"path": WC})["types"][0]["id"]
        S["wc"] = c.ok("place_family_instance", {"type_id": S["wc_t"], "level_id": L, "point": [1, 1]})["id"]
        sid, top, cn = stack(5, 4, -1.0, -0.1); S["s1"] = (sid, top)
        print("      bajante: conector superior", cn["origin_m"], "dir", cn["direction"])
        r = c.ok("route_pipe", {"level_id": L, "from": {"element_id": S["wc"]}, "to": {"element_id": sid, "connector_index": top}})
        print("      ruta:", r["segments"], "tramos |", r["connections"], "| pendiente", r["slope_percent"], "% |", r["length_m"], "m |", r["diameter_mm"], "mm")
        print("      camino:", r["path_m"])
        t.check(r["segments"] >= 3 and 1.0 < r["slope_percent"] < 3.0, "pendiente natural esperada ~1.8%%: %s" % r["slope_percent"])
        t.check(all(x in ("codo", "union", "directa") for x in r["connections"]), str(r["connections"]))
        cw = c.ok("list_connectors", {"element_id": S["wc"]})["connectors"][0]; t.check(cw["connected"], "el WC debe quedar conectado")
        cs = c.ok("list_connectors", {"element_id": sid})["connectors"][top]; t.check(cs["connected"], "la bajante debe quedar conectada")
        S["r1"] = r
    step("route_pipe WC -> bajante (pendiente natural, codos)", ruteo_natural)

    def ruteo_errores():
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": S["wc"]}, "to": {"element_id": S["s1"][0], "connector_index": S["s1"][1]}}, "libres")
        a, ta, _ = stack(6.5, 1.0, -1.0, -0.1); b, tb, _ = stack(2.0, 5.0, -1.0, -0.1)
        S["a"], S["ta"], S["b"], S["tb"] = a, ta, b, tb
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": a, "connector_index": ta}, "to": {"element_id": b, "connector_index": tb}}, "caida natural")
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": a}, "to": {"element_id": b, "connector_index": tb}}, "connector_index")
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": a, "connector_index": ta}, "to": {"element_id": a, "connector_index": ta}}, "mismo")
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": a, "connector_index": ta}, "to": {"element_id": 999999999}})
        S["a"], S["ta"], S["b"], S["tb"] = a, ta, b, tb
    step("route_pipe: errores claros (conectado, sin caida, indice, mismo)", ruteo_errores)

    def ruteo_pendiente():
        KT = c.ok("load_family", {"path": KO})["types"][0]["id"]
        k = c.ok("place_family_instance", {"type_id": KT, "level_id": L, "point": [6.5, 3.0], "host_id": floor})["id"]
        cs = c.ok("list_connectors", {"element_id": k})["connectors"]; sani = [i for i, x in enumerate(cs) if x.get("system") == "Sanitary"][0]
        print("      kohler:", cs[sani]["origin_m"], cs[sani]["direction"])
        n0 = cnt()
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": k, "connector_index": sani}, "to": {"element_id": S["b"], "connector_index": S["tb"]}, "slope_percent": 2}, "de frente")   # extremo mas alto que la ruta
        sb, tb2, _ = stack(7.0, 5.0, -3.0, -1.5)      # bajante cuyo extremo queda por DEBAJO de la ruta inclinada
        S["b"], S["tb"] = sb, tb2
        n0 = cnt()
        r = c.ok("route_pipe", {"level_id": L, "from": {"element_id": k, "connector_index": sani}, "to": {"element_id": S["b"], "connector_index": S["tb"]}, "slope_percent": 2})
        print("      ruta 2%:", r["segments"], "tramos |", r["connections"], "| pendiente", r["slope_percent"], "% |", r["length_m"], "m")
        print("      camino:", r["path_m"])
        t.check(r["slope_percent"] == 2, "pendiente forzada 2%")
        t.check(cnt() == n0 + r["segments"], "se crearon todos los tramos")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(cnt() == n0, "UN deshacer revierte toda la ruta (%d vs %d)" % (cnt(), n0))
        c.fails("route_pipe", {"level_id": L, "from": {"element_id": k, "connector_index": sani}, "to": {"element_id": S["b"], "connector_index": S["tb"]}, "slope_percent": 99}, "")
    step("route_pipe con slope_percent=2 desde el Kohler + un solo undo", ruteo_pendiente)

    def ramal():
        m = c.ok("create_pipe", {"level_id": L, "start": [1.0, 3.0], "end": [1.0, 5.5], "start_elevation_m": 0.3, "end_elevation_m": 0.3, "diameter_mm": 100})["id"]
        b = c.ok("create_pipe", {"level_id": L, "start": [3.0, 4.0], "end": [1.0, 4.0], "start_elevation_m": 0.3, "end_elevation_m": 0.3, "diameter_mm": 50})["id"]
        r = c.ok("connect_branch", {"branch_pipe": b, "main_pipe": m}); print("      T:", r)
        t.check(r["fitting"] == "T", str(r))
        t.check(cnt() >= 4, "la principal quedo partida en dos")
        far = c.ok("create_pipe", {"level_id": L, "start": [3.0, 3.2], "end": [2.0, 3.2], "start_elevation_m": 0.3, "end_elevation_m": 0.3, "diameter_mm": 50})["id"]
        c.fails("connect_branch", {"branch_pipe": far, "main_pipe": m}, "mm")
        c.fails("connect_branch", {"branch_pipe": m, "main_pipe": m}, "distintas")
        c.fails("connect_branch", {"branch_pipe": 999999999, "main_pipe": m})
    step("connect_branch: T en el centro de una tuberia", ramal)

    def rejillas():
        a = c.ok("create_grid", {"start": [0, -1], "end": [0, 7], "name": "EJE-A"})["id"]
        b = c.ok("create_grid", {"start": [8, -1], "end": [8, 7], "name": "EJE-B"})["id"]
        d = c.ok("create_grid", {"start": [-1, 3], "end": [9, 3], "name": "EJE-1"})["id"]
        c.fails("create_grid", {"start": [0, 0], "end": [1, 1], "name": "EJE-A"}, "Ya existe")
        c.fails("create_grid", {"start": [0, 0], "end": [0, 0.01]}, "corta")
        r = c.ok("create_dimension", {"view_id": plan, "element_a": a, "element_b": b}); print("      cota rejillas:", r)
        t.check(abs(r["value_m"] - 8.0) < 0.01, "8 m entre ejes")
        c.fails("create_dimension", {"view_id": plan, "element_a": a, "element_b": d}, "paralelas")
    step("create_grid + cota entre rejillas", rejillas)

    def parametros():
        r = c.ok("add_project_parameter", {"name": "Codigo MCP", "categories": ["Muros"], "type": "text"}); print("      ", r["applies_to"], r["categories"])
        c.fails("add_project_parameter", {"name": "Codigo MCP", "categories": ["Walls"]}, "Ya existe")
        c.fails("add_project_parameter", {"name": "Mal:Nombre", "categories": ["Walls"]}, "invalido")
        c.fails("add_project_parameter", {"name": "Otro", "categories": ["Inventada"]}, "ategoria")
        c.ok("add_project_parameter", {"name": "Cantidad MCP", "categories": ["Walls", "Doors"], "type": "integer", "applies_to": "type"})
        w = c.ok("get_elements_by_category", {"category": "Walls"})["elements"][0]["id"]
        c.ok("set_parameter", {"element_id": w, "name": "Codigo MCP", "value": "M-001"})
        ps = c.ok("get_element_parameters", {"element_id": w})["parameters"]
        t.check([x for x in ps if x["name"] == "Codigo MCP"][0]["value"] == "M-001", "el valor no se guardo")
        f = c.ok("list_schedule_fields", {"category": "Muros"})["fields"]; t.check("Codigo MCP" in f, "debe salir en las tablas")
    step("add_project_parameter (texto por instancia, entero por tipo) y uso", parametros)

    def vinculos():
        t.check(c.ok("list_links")["links"] == [], "sin vinculos al inicio")
        r = c.ok("link_revit_file", {"path": link_path}); print("      vinculo:", r)
        ls = c.ok("list_links")["links"]; print("      links:", ls); t.check(len(ls) == 1 and ls[0]["instances"], str(ls))
        c.fails("link_revit_file", {"path": os.path.join(t.TMP, "no_existe.rvt")}, "No existe")
        c.fails("link_revit_file", {"path": "relativo.rvt"}, "absoluta")
        c.fails("link_revit_file", {"path": link_path.replace(".rvt", ".rfa")}, ".rvt")
    step("link_revit_file + list_links", vinculos)

    def vistas():
        d = c.ok("duplicate_view", {"view_id": plan, "name": "Planta copia MCP"}); print("      duplicada:", d)
        dep = c.ok("duplicate_view", {"view_id": plan, "mode": "dependent", "name": "Planta dependiente MCP"})
        c.fails("duplicate_view", {"view_id": plan, "name": "Planta copia MCP"}, "Ya existe")
        c.fails("duplicate_view", {"view_id": plan, "mode": "clone"})
        tp = c.ok("list_view_templates", {"limit": 100}); print("      plantillas:", tp["total"], [x["name"] for x in tp["templates"]][:5])
        bad = next(x for x in tp["templates"] if x["type"] == "Elevation")
        c.fails("apply_view_template", {"view_id": d["id"], "template_id": bad["id"]}, "mismo tipo")
        good = next(x for x in tp["templates"] if x["type"] in ("FloorPlan", "EngineeringPlan"))
        ok = c.ok("apply_view_template", {"view_id": d["id"], "template_id": good["id"]})
        print("      plantilla aplicada:", ok)
        c.fails("apply_view_template", {"view_id": d["id"], "template_id": plan}, "plantilla")
    step("duplicate_view (duplicar, dependiente) + plantillas de vista", vistas)

    def revision():
        r = c.ok("review_model"); f = {x["check"]: x["count"] for x in r["findings"]}; print("      hallazgos:", f)
        t.check(not r["check_errors"], str(r["check_errors"]))
        t.check("sanitary_pipes_low_slope" in f, "debe detectar las tuberias sanitarias casi planas (la principal y el ramal del ramal en T)")
    step("review_model detecta tuberias sanitarias sin pendiente", revision)

    t.close_all(c); time.sleep(5)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
