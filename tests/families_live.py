"""Prueba viva minima de familias (1 proyecto temporal; los .rfa de Descargas SOLO se leen, no se modifican).
Despues: cerrar Revit y ejecutar python tests/clean_recent.py.  Uso: python tests/families_live.py"""
import hashlib, json, os, sys, time, shutil
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

DL = os.environ.get("REVIT_MCP_DOWNLOADS", r"C:\Users\Public\Downloads")
FILES = {"wc": "Sanitary_Toilets_Gala_EMMA-BTW-WC-pan-60x36-cm.rfa", "lavabo": "DURAVIT_072445-Vero-Air-Hand-Rinse-Bathroom-Sink.rfa",
         "kohler": "Toilet-Floor_Mount-KOHLER-Cimarron-K-3619.rfa", "sofa": "ETH_FU_Weave_Sofa.rfa"}
fails = []


def sha(p):
    return hashlib.sha256(open(p, "rb").read()).hexdigest()


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:600]))


def main():
    c = t.Client()
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    before = {k: sha(os.path.join(DL, v)) for k, v in FILES.items()}
    t.new_project(c, "familias")
    L = t.level_id(c)
    for a, b in (([0, 0], [4, 0]), ([4, 0], [4, 3]), ([4, 3], [0, 3]), ([0, 3], [0, 0])):
        c.ok("create_wall", {"level_id": L, "start": a, "end": b, "height_m": 3})
    floor = c.ok("create_floor", {"level_id": L, "boundary": [[0, 0], [4, 0], [4, 3], [0, 3]]})["id"]
    wall = c.ok("get_elements_by_category", {"category": "Muros"})["elements"][0]["id"]
    info = {}

    def carga():
        c.fails("load_family", {"path": "relativa\\wc.rfa"}, "absoluta")
        c.fails("load_family", {"path": "\\\\servidor\\s\\wc.rfa"})
        c.fails("load_family", {"path": os.path.join(DL, FILES["wc"]).replace(".rfa", ".rvt")}, ".rfa")
        c.fails("load_family", {"path": os.path.join(DL, "no_existe.rfa")}, "No existe")
        for k in ("wc", "lavabo", "kohler", "sofa"):
            r = c.ok("load_family", {"path": os.path.join(DL, FILES[k])})
            info[k] = r
            print("      %-7s -> %s | %s | %s | %d tipos" % (k, r["name"][:40], r["category"], r["placement"], r["type_count"]))
            t.check(r["type_count"] >= 1 and r["types"][0]["id"], "sin tipos")
        r = c.ok("load_family", {"path": os.path.join(DL, FILES["wc"])})
        t.check(r["already_loaded"], "segunda carga debe avisar already_loaded")
    step("load_family (4 .rfa reales, rutas invalidas, recarga)", carga)

    def lista():
        r = c.ok("list_families", {"name_contains": "toilet"}); print("      toilet:", [f["name"][:30] for f in r["families"]])
        r = c.ok("list_families", {"category": "Aparatos sanitarios"})
        t.check(r["total"] >= 1, "alias en espanol de categoria")
        names = " ".join(f["name"] for f in r["families"]).lower()
        t.check("emma" in names or "toilet" in names or "wc" in names, "no aparece el WC cargado: %s" % names[:200])
        c.fails("list_families", {"category": "Inventada"})
    step("list_families filtra por categoria en espanol", lista)

    def coloca(k, **kw):
        tid = info[k]["types"][0]["id"]
        return c.ok("place_family_instance", dict({"type_id": tid, "level_id": L, "point": [1.5, 1.5]}, **kw))

    placed = {}

    def coloca_todo():
        for k in ("wc", "lavabo", "kohler", "sofa"):
            pl = info[k]["placement"]
            try:
                if pl == "OneLevelBased":
                    r = coloca(k)
                elif pl == "WorkPlaneBased":
                    r = coloca(k, host_id=floor)
                elif pl == "OneLevelBasedHosted":
                    r = coloca(k, host_id=wall)
                else:
                    print("      %s: placement %s (no soportado, se espera error claro)" % (k, pl)); c.fails("place_family_instance", {"type_id": info[k]["types"][0]["id"], "level_id": L, "point": [1, 1]}, "soportado"); continue
                placed[k] = r
                print("      %-7s %s en %s host=%s conectores=%s" % (k, pl, r.get("location_m"), (r.get("host") or {}).get("id"), r.get("connectors")))
            except Exception as e:
                print("      %s (%s) -> %s" % (k, pl, str(e)[:200])); raise
        t.check(placed, "no se coloco ninguna")
    step("place_family_instance segun el tipo de colocacion de cada familia", coloca_todo)

    def validaciones():
        any_t = next(iter(info.values()))["types"][0]["id"]
        c.fails("place_family_instance", {"type_id": L, "level_id": L, "point": [1, 1]}, "tipo de familia")
        c.fails("place_family_instance", {"type_id": any_t, "level_id": any_t, "point": [1, 1]}, "nivel")
        c.fails("place_family_instance", {"type_id": any_t, "level_id": L, "point": [1, 1], "host_id": 999999999})
        wp = [k for k in info if info[k]["placement"] == "WorkPlaneBased"]
        if wp:
            c.fails("place_family_instance", {"type_id": info[wp[0]]["types"][0]["id"], "level_id": L, "point": [1, 1]}, "host_id")
    step("place_family_instance valida tipo, nivel y anfitrion", validaciones)

    def batch_y_undo():
        k = next(k for k in info if info[k]["placement"] == "OneLevelBased") if any(info[k]["placement"] == "OneLevelBased" for k in info) else None
        if not k: print("      (sin familia por nivel; se omite)"); return
        n0 = c.ok("get_elements_by_category", {"category": info[k]["category"].replace(" ", "")})["total"] if False else None
        tid = info[k]["types"][0]["id"]
        c.ok("batch_execute", {"operations": [{"tool": "place_family_instance", "arguments": {"type_id": tid, "level_id": L, "point": [3, 2]}},
                                              {"tool": "place_family_instance", "arguments": {"type_id": tid, "level_id": L, "point": [3.5, 2]}}]})
        c.ok("undo_last_action"); time.sleep(2.5)
    step("place_family_instance dentro de batch_execute + undo", batch_y_undo)

    def revision():
        r = c.ok("review_model"); print("      hallazgos:", {f["check"]: f["count"] for f in r["findings"]})
        t.check(not r["check_errors"], str(r["check_errors"]))
        for k, v in placed.items():
            i = c.ok("inspect_element", {"element_id": v["id"]})
            print("      inspect %s: tamano %s issues %s" % (k, i.get("size_m"), i["issues"]))
    step("review_model / inspect_element sobre lo colocado", revision)

    def originales():
        for k, v in FILES.items():
            t.check(sha(os.path.join(DL, v)) == before[k], "SE MODIFICO el .rfa original: " + v)
    step("los .rfa de Descargas quedaron intactos (hash identico)", originales)

    t.close_all(c); time.sleep(5)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    print("Ahora: cierra Revit y ejecuta python tests/clean_recent.py")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
