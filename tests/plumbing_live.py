"""Prueba viva de plomeria/cantidades/muros por poligono (1 proyecto temporal con plantilla de plomeria; los .rfa de
Descargas solo se leen). Despues: cerrar Revit y python tests/clean_recent.py.  Uso: python tests/plumbing_live.py"""
import hashlib, json, os, sys, time, shutil
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\Plumbing-Default_Metric.rte"
WC = os.path.join(os.environ.get("REVIT_MCP_DOWNLOADS", r"C:\Users\Public\Downloads"), "Sanitary_Toilets_Gala_EMMA-BTW-WC-pan-60x36-cm.rfa")
KO = os.path.join(os.environ.get("REVIT_MCP_DOWNLOADS", r"C:\Users\Public\Downloads"), "Toilet-Floor_Mount-KOHLER-Cimarron-K-3619.rfa")
fails = []


def sha(p):
    return hashlib.sha256(open(p, "rb").read()).hexdigest()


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
    h0 = (sha(WC), sha(KO))
    path = os.path.join(t.TMP, "plomeria.rvt")
    c.ok("create_project", {"path": path, "template": TEMPLATE})
    lv = t.items(c.ok("list_levels")); print("      niveles:", [(x["name"], x["id"]) for x in lv])
    views = [v["name"] for v in t.items(c.ok("list_views"))][:6]; print("      vistas:", views)
    L = next((x["id"] for x in lv if x["name"].lower().endswith("1")), lv[0]["id"])
    S = {}

    def tipos():
        r = c.ok("list_pipe_types"); print("      tubos:", [x["name"] for x in r["pipe_types"]][:6], "| sistemas:", [(x["name"], x["classification"]) for x in r["system_types"]][:8])
        t.check(r["pipe_types"] and r["system_types"], "la plantilla de plomeria debe traer tipos")
        S["sys"] = r["system_types"]
    step("list_pipe_types con plantilla de plomeria", tipos)

    def poligono():
        r = c.ok("create_wall_loop", {"level_id": L, "points": [[0, 0], [5, 0], [5, 4], [0, 4]], "height_m": 2.8})
        t.check(r["count"] == 4 and abs(r["total_length_m"] - 18) < 0.01, str(r))
        c.ok("create_floor", {"level_id": L, "boundary": [[0, 0], [5, 0], [5, 4], [0, 4]]})
        S["floor"] = c.ok("get_elements_by_category", {"category": "Pisos"})["elements"][0]["id"]
        c.fails("create_wall_loop", {"level_id": L, "points": [[0, 0], [0, 0], [1, 1]]}, "cerca")
        c.fails("create_wall_loop", {"level_id": L, "points": [[0, 0], [1, 0]]}, "3 a 100")
        r2 = c.ok("create_wall_loop", {"level_id": L, "points": [[10, 0], [12, 0], [12, 2]], "closed": False})
        t.check(r2["count"] == 2, "polilinea abierta = 2 muros")
        c.ok("undo_last_action"); time.sleep(2.5)
        n = c.ok("get_elements_by_category", {"category": "Walls"})["total"]
        t.check(n == 4, "un deshacer revierte toda la polilinea (muros=%d, esperado 4)" % n)
    step("create_wall_loop (cerrado, abierto, un solo undo)", poligono)

    def cantidades():
        r = c.ok("get_quantities", {"category": "Muros", "group_by": "none"})
        g = r["groups"][0]; print("      muros:", g)
        t.check(g["count"] == 4 and abs(g["length_m"] - 18) < 0.1, "4 muros, 18 m")
        t.check(abs(g["area_m2"] - 18 * 2.8) < 6, "area de muros plausible (%s)" % g["area_m2"])
        r = c.ok("get_quantities", {"category": "Floors"}); t.check(r["total_elements"] == 1, "un piso")
        c.fails("get_quantities", {"category": "Inventada"})
    step("get_quantities (muros por area/longitud, pisos)", cantidades)

    def aparato():
        w = c.ok("load_family", {"path": WC}); S["wc_t"] = w["types"][0]["id"]
        r = c.ok("place_family_instance", {"type_id": S["wc_t"], "level_id": L, "point": [1, 1]}); S["wc"] = r["id"]
        cs = c.ok("list_connectors", {"element_id": S["wc"]})
        print("      conectores del WC:", json.dumps(cs["connectors"])[:500])
        t.check(cs["connectors"], "el WC debe tener conectores")
        S["wc_c"] = cs["connectors"][0]
    step("WC Gala: colocar y list_connectors", aparato)

    def tuberia():
        c0 = S["wc_c"]; print("      dominio:", c0["domain"], "diametro:", c0.get("diameter_mm"))
        r = c.ok("create_pipe", {"level_id": L, "from_element_id": S["wc"], "from_connector_index": 0, "end": [1, 3], "slope_percent": 2})
        print("      tubo 1:", json.dumps(r)[:400]); S["p1"] = r
        t.check(r["connected_to_start"], "queda conectada al aparato")
        t.check(1.9 < r["slope_percent"] < 2.1, "pendiente 2%%: %s" % r["slope_percent"])
        t.check(abs(r["length_m"] - 1.7) < 0.1, "longitud 1.7 m (del conector en y=1.3 a y=3): %s" % r["length_m"])
        cc = c.ok("list_connectors", {"element_id": S["wc"]})["connectors"][0]
        t.check(cc["connected"] and S["p1"]["id"] in cc["connected_to"], "el conector del WC refleja la conexion")
        c.fails("create_pipe", {"level_id": L, "from_element_id": S["wc"], "from_connector_index": 0, "end": [2, 2]}, "ya esta conectado")
        c.fails("create_pipe", {"level_id": L, "from_element_id": S["wc"], "from_connector_index": 9, "end": [2, 2]}, "fuera de rango")
        c.fails("create_pipe", {"level_id": L, "start": [0, 0], "end": [0, 0]}, "corta")
        c.fails("create_pipe", {"level_id": L, "start": [0, 0], "end": [1, 0], "pipe_type": "NoExiste"}, "NoExiste")
    step("create_pipe desde el conector del WC con 2% de pendiente", tuberia)

    def segundo():
        p1 = S["p1"]; e = p1["end_m"]
        r = c.ok("create_pipe", {"level_id": L, "start": [e[0], e[1]], "start_elevation_m": e[2], "end": [4, 3], "slope_percent": 2, "diameter_mm": 100})
        print("      tubo 2:", json.dumps(r)[:300]); S["p2"] = r
        cn = c.ok("connect_pipes", {"a": {"element_id": p1["id"]}, "b": {"element_id": r["id"]}})
        print("      conexion:", cn["connection"], "gap", cn["gap_m"], "accesorio", cn["fitting_id"])
        t.check(cn["connection"] in ("codo", "union", "directa"), str(cn))
        q = c.ok("get_quantities", {"category": "PipeCurves", "group_by": "none"})["groups"][0]
        print("      tuberias:", q); t.check(q["count"] == 2 and q["length_m"] > 3, "2 tuberias, >3 m")
        f = c.ok("get_quantities", {"category": "PipeFitting", "group_by": "none"})
        print("      accesorios:", f["total_elements"])
    step("segundo tramo + connect_pipes (codo) + cantidades de tuberia", segundo)

    def kohler():
        k = c.ok("load_family", {"path": KO}); kt = k["types"][0]["id"]
        r = c.ok("place_family_instance", {"type_id": kt, "level_id": L, "point": [3.5, 1], "host_id": S["floor"]})
        cs = c.ok("list_connectors", {"element_id": r["id"]})["connectors"]
        print("      kohler conectores:", [(x["domain"], x.get("diameter_mm"), x.get("system")) for x in cs])
        piping = [i for i, x in enumerate(cs) if x["domain"] == "DomainPiping" and x.get("system") == "Sanitary"]
        t.check(piping, "el Kohler debe tener conector sanitario")
        cn = cs[piping[0]]; d = cn["direction"]; print("      conector sanitario:", cn["origin_m"], "direccion", d)
        c.fails("create_pipe", {"level_id": L, "from_element_id": r["id"], "from_connector_index": piping[0], "end": [0.5, 3.9] if abs(d[2]) > 0.9 else [3.5, 1.0 + (1 if d[1] <= 0 else -1) * 0.0 + 0.0001 * 0] if False else [0.5, 3.9]}, "direccion del conector")
        o = cn["origin_m"]; L1 = 1.0
        end = [round(o[0] + d[0] * L1, 4), round(o[1] + d[1] * L1, 4)]
        p = c.ok("create_pipe", {"level_id": L, "from_element_id": r["id"], "from_connector_index": piping[0], "end": end, "end_elevation_m": round(o[2] + d[2] * L1, 4)})
        print("      tubo kohler:", p["length_m"], "m", p["diameter_mm"], "mm", "conectado:", p["connected_to_start"])
        t.check(p["connected_to_start"] and abs(p["length_m"] - 1.0) < 0.05, "1 m desde el conector")
    step("WC Kohler (sobre piso): conectores y tuberia", kohler)

    def revision():
        r = c.ok("review_model"); print("      hallazgos:", {f["check"]: f["count"] for f in r["findings"]})
        t.check(not r["check_errors"], str(r["check_errors"]))
        w = c.ok("get_warnings"); print("      advertencias:", [(g["count"], g["description"][:60]) for g in w["groups"]][:4])
        cl = c.ok("check_clashes", {"category_a": "PipeCurves", "category_b": "Walls"}); print("      tuberias vs muros:", cl["clashes_found"])
    step("review_model / warnings / clashes con tuberias", revision)

    def deshacer():
        n0 = c.ok("get_quantities", {"category": "PipeCurves", "group_by": "none"})["groups"][0]["count"]
        c.ok("batch_execute", {"operations": [
            {"tool": "create_pipe", "arguments": {"level_id": L, "start": [0.5, 3.5], "end": [2, 3.5], "slope_percent": 1}},
            {"tool": "create_wall_loop", "arguments": {"level_id": L, "points": [[6, 0], [8, 0], [8, 2]]}}]})
        c.ok("undo_last_action"); time.sleep(2.5)
        n1 = c.ok("get_quantities", {"category": "PipeCurves", "group_by": "none"})["groups"][0]["count"]
        t.check(n1 == n0, "undo del batch con tuberia (%d vs %d)" % (n1, n0))
    step("create_pipe + create_wall_loop en batch y un solo undo", deshacer)

    step("los .rfa quedaron intactos", lambda: t.check((sha(WC), sha(KO)) == h0, "SE MODIFICO un .rfa"))
    t.close_all(c); time.sleep(5)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    print("Ahora: cierra Revit y ejecuta python tests/clean_recent.py")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
