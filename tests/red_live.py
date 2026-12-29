"""Prueba viva de create_pipe_network, configure_pipe_system y bottom_height_m. Requiere Revit abierto SIN documentos.
Crea 1 proyecto temporal. Despues: cerrar Revit y python tests/clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t
sys.stdout.reconfigure(encoding="utf-8")
PLANTILLAS = [r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\Plumbing-Default_Metric.rte", r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\Systems-Default_Metric.rte", r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"]
fails = []


def step(name, fn):
    try:
        r = fn(); print("OK    " + name + (" | " + str(r) if r else ""))
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:1200]))


def s(a, b, d, **k):
    return dict(start=list(a), end=list(b), diameter_mm=d, **k)


def main():
    c = t.Client(timeout=200)
    err, text, _ = c.call("get_context")
    if err or json.loads(text)["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    c.ok("create_project", {"path": os.path.join(t.TMP, "red.rvt"), "template": next(p for p in PLANTILLAS if os.path.exists(p))})
    L = sorted(t.items(c.ok("list_levels")), key=lambda x: x["elevation_m"])[0]["id"]
    tipos = [q["name"] for q in c.ok("list_pipe_types")["pipe_types"]]; print("      tipos:", tipos)
    n = lambda: c.ok("get_elements_by_category", {"category": "PipeCurves", "limit": 1})["total"]

    def sistema():
        r = c.ok("configure_pipe_system", {"name": "HERA AF", "classification": "cold_water", "color": [0, 90, 200], "abbreviation": "AF", "line_pattern": "solid", "line_weight": 5, "calculate_flow": False})
        t.check(r["created"] and r["abbreviation"] == "AF", r)
        t.check(not c.ok("configure_pipe_system", {"name": "HERA AF", "color": [0, 0, 255]})["created"], "lo creo dos veces")
        c.fails("configure_pipe_system", {"name": "HERA X"}, "classification")
        c.fails("configure_pipe_system", {"name": "HERA AF", "classification": "sanitary"}, "otra clasificacion")
        c.fails("configure_pipe_system", {"name": "HERA AF", "line_pattern": "no existe esto"}, "Disponibles")
        c.ok("configure_pipe_system", {"name": "HERA AN", "classification": "sanitary", "abbreviation": "AN", "color": [120, 60, 0]})
    step("crear y ajustar sistemas con color y abreviatura", sistema)

    def agua():
        r = c.ok("create_pipe_network", {"level_id": L, "system_type": "HERA AF", "segments": [
            s((0, 0, 2), (4, 0, 2), 32), s((2, 0, 2), (2, 3, 2), 32), s((4, 0, 2), (4, 0, 0.5), 32), s((4, 0, 0.5), (4, 2, 0.5), 25), s((2, 3, 2), (2, 5, 2), 20)]})
        ks = sorted(f["kind"] for f in r["fittings"])
        t.check(any(k.startswith("reduccion") for k in ks), "no informa las reducciones: %s" % ks)
        t.check(len(r["pipes"]) == 6 and "T" in ks and "codo" in ks and not r.get("unjoined"), (ks, r))
        g = c.ok("get_warnings"); t.check("flujo" not in json.dumps(g, ensure_ascii=False).lower(), "quedaron avisos de flujo: %s" % str(g)[:300])
        return ks
    step("T a medio tramo, codos y cambios de diametro", agua)

    def falla():
        a = n()
        c.fails("create_pipe_network", {"level_id": L, "segments": [s((10, 0, 1), (11, 0, 1), 25), s((11, 0, 1), (11, 1, 1), 25), s((11, 0, 1), (11.7, 0.7, 1.7), 25)]}, "No se pudieron unir")
        t.check(n() == a, "quedaron tubos de una red fallida")
        r = c.ok("create_pipe_network", {"level_id": L, "allow_unjoined": True, "segments": [s((10, 0, 1), (11, 0, 1), 25), s((11, 0, 1), (11, 1, 1), 25), s((11, 0, 1), (11.7, 0.7, 1.7), 25)]})
        t.check(len(r["unjoined"]) == 1, r)
        c.fails("create_pipe_network", {"level_id": L, "segments": [s((0, 0, 1), (0.001, 0, 1), 25)]}, "corto")
        b = n(); c.call("create_pipe_network", {"level_id": L, "dry_run": True, "segments": [s((20, 0, 1), (22, 0, 1), 25)]}); t.check(n() == b, "dry_run dejo tubos")
    step("un punto imposible no deja nada; allow_unjoined lo reporta", falla)

    def drenaje():
        out = []
        e, x, _ = c.call("create_pipe_network", {"level_id": L, "segments": [s((30, 0, 0), (34, 0, -.08), 100), s((32, 0, -.04), (31, 1, -.0117), 50)]}); t.check(e and "create_pipe_wye_family" in x, "sin la pieza debe decir como crearla: " + x)
        for a, b, g in ((100, 50, 45), (100, 80, 45), (100, 50, 89)):
            r = c.ok("create_pipe_wye_family", {"folder": t.TMP, "main_diameter_mm": a, "branch_diameter_mm": b, "angle_deg": g}); c.ok("load_family", {"path": r["path"]})
        c.fails("create_pipe_wye_family", {"folder": t.TMP, "main_diameter_mm": 100, "branch_diameter_mm": 50}, "Ya existe")
        for nom, seg in (("T a 90", [s((20, 0, 0), (24, 0, -.08), 100), s((22, 0, -.04), (22, 1, -.02), 50)]), ("Y a 45", [s((30, 0, 0), (34, 0, -.08), 100), s((32, 0, -.04), (31, 1, -.04 + 1.41421 * .02), 50)])):
            for ty in tipos:
                e, x, _ = c.call("create_pipe_network", {"level_id": L, "system_type": "HERA AN", "segments": seg, "pipe_type": ty})
                out.append("%s/%s: %s" % (nom, ty, "NO " + x[:160] if e else [f["family"] for f in json.loads(x)["fittings"]]))
        print("     ", "\n      ".join(out))
        t.check(not any(" NO " in o for o in out), "hay ramales que no se unieron")
        for z, a in (((52, 0, 1), .06), ((52, -1, -.01), -.0)):   # bajada vertical y ramal con pendiente sobre bajante
            r = c.ok("create_pipe_network", {"level_id": L, "system_type": "HERA AN", "pipe_type": tipos[0], "segments": [s((51, 0, -.01 * 0), (53, 0, -.04), 100), s((52, 0, -.02), z, 50)] if a else [s((56, 0, 1), (56, 0, -1), 100), s((56, 0, -.2), (56, 1, -.18), 50)]})
            t.check([f["kind"] for f in r["fittings"]] == ["T inclinada"], r)
        r = c.ok("create_pipe_network", {"level_id": L, "system_type": "HERA AN", "pipe_type": tipos[0], "segments": [s((40, 0, 0), (43, 0, -.06), 100), s((41.5, 0, -.03), (41.5 + .7, -.7, -.03 + .0198), 80)]})
        y = c.ok("inspect_element", {"element_id": next(f["id"] for f in r["fittings"] if f["kind"] == "Y")}); con = c.ok("list_connectors", {"element_id": next(f["id"] for f in r["fittings"] if f["kind"] == "Y")})
        t.check(json.dumps(con).count('"connected": true') == 3, con)
        pz = sum(q["length_m"] for q in r["pipes"]); t.check(3.3 < pz < 3.99, "los tubos no se recortaron a la Y: %.3f" % pz)
    step("ramales de drenaje con pendiente", drenaje)

    def vista():
        v = next(q for q in t.items(c.ok("list_views")) if q.get("type") == "FloorPlan")
        c.ok("configure_view", {"view_id": v["id"], "bottom_height_m": -0.6})
        w = next((q for q in t.items(c.ok("list_views")) if q.get("type") == "CeilingPlan"), None)
        if w: c.fails("configure_view", {"view_id": w["id"], "bottom_height_m": -0.6}, "solo en plantas de piso")
        c.fails("configure_view", {"view_id": v["id"], "cut_height_m": 1.0, "bottom_height_m": 3.0}, "bottom_height_m")
    def colores():
        v = next(q for q in t.items(c.ok("list_views")) if q.get("type") == "FloorPlan"); p = [q["id"] for q in t.items(c.ok("get_elements_by_category", {"category": "PipeCurves", "limit": 5}))]
        t.check(c.ok("set_elements_graphics", {"view_id": v["id"], "element_ids": p, "color": [200, 0, 0], "line_weight": 7, "line_pattern": "solid"})["count"] == len(p), "no aplico"); c.ok("set_elements_graphics", {"view_id": v["id"], "element_ids": p, "reset": True})
        c.fails("set_elements_graphics", {"view_id": v["id"], "element_ids": p}, "Indica color")
    step("color por elemento en una vista", colores)
    step("la vista alcanza a ver bajo el piso", vista)
    print("\n" + ("FALLARON: " + ", ".join(fails) if fails else "TODO OK")); c.p.kill(); return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
