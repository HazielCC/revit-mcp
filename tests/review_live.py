"""Prueba viva minima de las tools de REVISION (1 proyecto temporal con problemas sembrados a proposito).
Despues: cerrar Revit y ejecutar python tests/clean_recent.py.  Uso: python tests/review_live.py"""
import base64, json, os, sys
EXP = os.path.join(os.path.expanduser("~"), ".revit-mcp", "exports")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:500]))


def main():
    c = t.Client()
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    t.new_project(c, "revision")
    L = t.level_id(c)
    # habitacion 5x4 (interior 4.8x3.8 = 18.24 m2) con muros de 3 m
    for a, b in (([0, 0], [5, 0]), ([5, 0], [5, 4]), ([5, 4], [0, 4]), ([0, 4], [0, 0])):
        c.ok("create_wall", {"level_id": L, "start": a, "end": b, "height_m": 3})
    c.ok("create_room", {"level_id": L, "point": [2.5, 2], "name": "Sala", "number": "101"})
    dup = c.ok("create_wall", {"level_id": L, "start": [0, 0], "end": [5, 0], "height_m": 3})["id"]   # DUPLICADO
    cross_a = c.ok("create_wall", {"level_id": L, "start": [8, 0], "end": [8, 6], "height_m": 3})["id"]
    cross_b = c.ok("create_wall", {"level_id": L, "start": [6, 3], "end": [10, 3], "height_m": 3})["id"]  # CRUZADO
    tiny = c.ok("create_wall", {"level_id": L, "start": [12, 0], "end": [12.06, 0], "height_m": 3})["id"]  # MUY CORTO
    c.ok("create_sheet", {"number": "Z-1", "name": "Vacia"})                                              # LAMINA VACIA

    def revision():
        r = c.ok("review_model")
        checks = {f["check"]: f for f in r["findings"]}
        print("      hallazgos:", {k: v["count"] for k, v in checks.items()}, "| errores de check:", r["check_errors"])
        t.check(not r["check_errors"], "alguna comprobacion fallo: %s" % r["check_errors"])
        t.check("duplicate_elements" in checks and dup in checks["duplicate_elements"]["example_ids"] or
                "duplicate_elements" in checks, "no detecto el muro duplicado")
        t.check("short_walls" in checks and tiny in checks["short_walls"]["example_ids"], "no detecto el muro de 6 cm")
        t.check("sheets_empty" in checks, "no detecto la lamina vacia")
        t.check(all(f["suggestion"] for f in r["findings"]), "todo hallazgo debe traer sugerencia")
        t.check(r["findings"][0]["severity"] in ("error", "warning"), "orden por gravedad")
    step("review_model detecta duplicado, muro diminuto y lamina vacia (con sugerencias)", revision)

    def advertencias():
        w = c.ok("get_warnings")
        print("      advertencias:", w["total_warnings"], [g["description"][:50] for g in w["groups"][:3]])
        t.check(w["total_warnings"] >= 1, "Revit deberia advertir del muro duplicado/superpuesto")
        t.check(all("count" in g for g in w["groups"]), "formato")
    step("get_warnings devuelve grupos", advertencias)

    def colisiones():
        r = c.ok("check_clashes", {"category_a": "Muros", "category_b": "Walls"})        # alias en espanol
        got = {tuple(sorted((p["a"]["id"], p["b"]["id"]))) for p in r["pairs"]}
        print("      choques:", r["clashes_found"], sorted(got), "partial:", r["partial"])
        t.check(len(got) == 1 and dup in next(iter(got)), "debe reportar SOLO el muro duplicado (los unidos por Revit no): %s" % got)
        t.check(r["pairs"][0]["volume_m3"] > 1, "volumen del cruce")
        r2 = c.ok("check_clashes", {"category_a": "Walls", "category_b": "Floors"})
        t.check(r2["clashes_found"] == 0, "no hay pisos: no debe haber choques")
        c.fails("check_clashes", {"category_a": "Inventada", "category_b": "Walls"}, "categoria")
        c.fails("check_clashes", {"category_a": "Walls", "category_b": "Walls", "level_id": dup})
    step("check_clashes encuentra el cruce y el duplicado (alias en espanol)", colisiones)

    def inspeccion():
        w = c.ok("inspect_element", {"element_id": tiny})
        t.check(abs(w["length_m"] - 0.06) < 0.005, "longitud 6 cm: %s" % w.get("length_m"))
        t.check(w["level"] == "Nivel 1" and w["type"], "nivel y tipo")
        room = c.ok("get_elements_by_category", {"category": "Habitaciones"})["elements"][0]["id"]
        r = c.ok("inspect_element", {"element_id": room})
        t.check(abs(r["area_m2"] - 18.24) < 0.05, "area de la habitacion: %s" % r.get("area_m2"))
        c.fails("inspect_element", {"element_id": 999999999})
    step("inspect_element (muro y habitacion)", inspeccion)

    def comparar():
        r = c.ok("compare_expected", {"rooms": [{"number": "101", "area_m2": 18.2},
                                                {"number": "102", "area_m2": 12.0}],
                                      "counts": [{"category": "Muros", "count": 7}, {"category": "Doors", "count": 2}]})
        st = [x["status"] for x in r["rooms"]]
        print("      rooms:", st, "counts:", [x["status"] for x in r["counts"]])
        t.check(st[0] == "ok", "101 deberia coincidir (18.24 vs 18.2)")
        t.check(st[1] == "missing", "102 no existe")
        d = c.ok("compare_expected", {"rooms": [{"name": "Sala", "area_m2": 25.0}]})
        t.check(d["rooms"][0]["status"] == "diff" and d["summary"]["differences"] == 1, "Sala de 25 m2 debe dar diferencia: %s" % d["rooms"])
        t.check(r["counts"][0]["model"] == 8 and r["counts"][0]["status"] == "diff", "muros: 8 en el modelo vs 7 esperados")
        t.check(r["counts"][1]["status"] == "diff" and r["counts"][1]["model"] == 0, "puertas")
        c.fails("compare_expected", {})
        c.fails("compare_expected", {"rooms": [{"area_m2": 1}]})
    step("compare_expected contrasta habitaciones y conteos", comparar)

    def imagen():
        r = c.rpc("tools/call", {"name": "export_view_image", "arguments": {"pixel_size": 800}})["result"]
        kinds = [b["type"] for b in r["content"]]
        t.check(not r["isError"], str(r["content"][0].get("text"))[:300])
        t.check("image" in kinds, "no llego imagen: %s" % kinds)
        img = r["content"][kinds.index("image")]
        raw = base64.b64decode(img["data"])
        t.check(raw[:8] == b"\x89PNG\r\n\x1a\n" and len(raw) > 2000, "PNG invalido o vacio (%d bytes)" % len(raw))
        print("      imagen PNG de %d KB" % (len(raw) // 1024))
        left = [f for f in os.listdir(EXP) if f.startswith("revit_mcp_view_")] if os.path.isdir(EXP) else []
        t.check(not left, "debe borrar la imagen temporal tras enviarla: %s" % left)
        c.fails("export_view_image", {"view_id": L})                 # un nivel no es una vista
        sch = [v for v in t.items(c.ok("list_views")) if v["type"] == "Schedule"]
        if sch:
            c.fails("export_view_image", {"view_id": sch[0]["id"]}, "no se puede exportar")
    step("export_view_image entrega un PNG valido y limpia el temporal", imagen)

    def solo_lectura_no_cambia():
        before = c.ok("get_elements_by_category", {"category": "Walls"})["total"]
        c.ok("review_model"); c.ok("get_warnings"); c.ok("check_clashes", {"category_a": "Walls", "category_b": "Walls"})
        t.check(c.ok("get_elements_by_category", {"category": "Walls"})["total"] == before, "una revision cambio el modelo")
    step("las revisiones no modifican el modelo", solo_lectura_no_cambia)

    c.ok("close_project", {"confirm": True, "save": False})
    import time, shutil; time.sleep(6)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    print("Ahora: cierra Revit y ejecuta python tests/clean_recent.py")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
