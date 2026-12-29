"""Prueba viva de ARQUITECTURA DE VIVIENDA: levantar una casa completa (muros exteriores e interiores, puertas, ventanas,
pisos, habitaciones, escalera, cubierta) y editarla (mover, copiar, girar, alargar, borrar, deshacer, cambiar tipo/altura).
Cada paso informa OK/FALLO; los FALLO son huecos del MCP. Crea 1 proyecto temporal. Despues: cerrar Revit y clean_recent.py."""
import json, os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []
S = {}


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def eid(r):
    if isinstance(r, dict):
        for k in ("id", "element_id", "wall_id"):
            if k in r: return r[k]
    raise AssertionError("sin id en la respuesta: %s" % str(r)[:200])


def near(a, b, tol):
    return abs(a - b) <= tol


def main():
    c = t.Client(timeout=300)
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    c.ok("create_project", {"path": os.path.join(t.TMP, "casa.rvt"), "template": TEMPLATE})

    def p_levels():
        lv = sorted(t.items(c.ok("list_levels")), key=lambda x: x["elevation_m"])
        S["L1"] = lv[0]["id"]
        r = c.ok("create_level", {"name": "Nivel 2", "elevation_m": 2.8})
        S["L2"] = eid(r)
        wt = t.items(c.ok("list_wall_types")); S["wall_types"] = [w["name"] for w in wt]
        print("      tipos de muro:", S["wall_types"][:6])
    step("niveles y tipos de muro", p_levels)

    def p_inventory():
        for cat in ("Doors", "Windows", "Furniture"):
            f = c.ok("list_families", {"category": cat})
            print("      %s cargadas: %d %s" % (cat, f["total"], [x["name"] for x in f["families"]][:4]))
            S["fam_" + cat] = f["families"]
    step("inventario de familias de puertas y ventanas en el proyecto", p_inventory)

    def p_walls():
        r = c.ok("create_wall_loop", {"level_id": S["L1"], "points": [[0, 0], [10, 0], [10, 8], [0, 8]], "height_m": 2.8})
        S["ext"] = r["wall_ids"]; assert len(S["ext"]) == 4, r
        S["wA"] = eid(c.ok("create_wall", {"level_id": S["L1"], "start": [5, 0], "end": [5, 8], "height_m": 2.8}))
        S["wB"] = eid(c.ok("create_wall", {"level_id": S["L1"], "start": [5, 4], "end": [10, 4], "height_m": 2.8}))
        q = c.ok("get_quantities", {"category": "Walls", "group_by": "none"})
        print("      muros:", json.dumps(q)[:200])
    step("muros exteriores (4) e interiores (2)", p_walls)

    def p_rooms():
        for nm, pt in [("Sala", [2.5, 4]), ("Cocina", [7.5, 2]), ("Recamara", [7.5, 6])]:
            r = c.ok("create_room", {"level_id": S["L1"], "point": pt, "name": nm})
            S["room_" + nm] = r
            print("      %s: %s m2" % (nm, r.get("area_m2") if isinstance(r, dict) else r))
        a = {nm: S["room_" + nm].get("area_m2") for nm in ("Sala", "Cocina", "Recamara")}
        assert a["Sala"] and 33 < a["Sala"] < 40.5, a
        assert a["Cocina"] and 16 < a["Cocina"] < 20.5, a
    step("tres habitaciones con area esperada", p_rooms)

    def p_floor():
        c.ok("create_floor", {"level_id": S["L1"], "boundary": [[0, 0], [10, 0], [10, 8], [0, 8]]})
        S["floor2"] = eid(c.ok("create_floor", {"level_id": S["L2"], "boundary": [[0, 0], [10, 0], [10, 8], [0, 8]]}))
    step("pisos en nivel 1 y nivel 2", p_floor)

    def p_roof():
        r = c.ok("create_roof", {"level_id": S["L2"], "boundary": [[-0.5, -0.5], [10.5, -0.5], [10.5, 8.5], [-0.5, 8.5]], "slope_percent": 20})
        S["roof"] = eid(r)
    step("cubierta con pendiente sobre el nivel 2", p_roof)

    def p_stairs():
        r = c.ok("create_stairs", {"base_level_id": S["L1"], "top_level_id": S["L2"], "start": [1, 1], "end": [1, 6.5], "width_m": 1.0})
        print("      escalera:", json.dumps(r)[:260])
        w = c.ok("get_warnings", {})
        bad = [x for x in json.dumps(w).lower().split('"') if "escalera" in x or "stair" in x]
        assert not bad, "la escalera genera advertencias de Revit: %s" % bad[:2]
        assert abs(r["steps"] * r["riser_mm"] - 2800) < 25, "contrahuellas x altura no suman 2.80 m: %s" % r
    step("escalera recta entre niveles", p_stairs)

    def p_doors():
        doors = S.get("fam_Doors") or []
        wins = S.get("fam_Windows") or []
        assert doors, "el proyecto no tiene ninguna familia de PUERTA cargada y no hay biblioteca en el equipo"
        dt = doors[0]["types"][0]["id"]
        S["door1"] = eid(c.ok("place_family_instance", {"type_id": dt, "level_id": S["L1"], "point": [2, 0], "host_id": S["ext"][0]}))
        S["door2"] = eid(c.ok("place_family_instance", {"type_id": dt, "level_id": S["L1"], "point": [5, 2], "host_id": S["wA"]}))
        assert wins, "el proyecto no tiene ninguna familia de VENTANA cargada"
        wt = wins[0]["types"][0]["id"]
        for pt, h in [([8, 0], S["ext"][0]), ([0, 4], S["ext"][3]), ([8, 8], S["ext"][2])]:
            c.ok("place_family_instance", {"type_id": wt, "level_id": S["L1"], "point": pt, "host_id": h, "elevation_m": 0.9})
    step("puertas y ventanas en muros", p_doors)

    def p_edit():
        # mover el muro interior A medio metro: la habitacion cambia de area
        before = c.ok("inspect_element", {"element_id": S["wA"]})
        c.ok("move_elements", {"element_ids": [S["wA"]], "dx_m": 0.5})
        after = c.ok("inspect_element", {"element_id": S["wA"]})
        dx = after["start_m"][0] - before["start_m"][0]
        assert near(dx, 0.5, 0.01), "el muro no se movio 0.5 m: %s -> %s" % (before.get("start_m"), after.get("start_m"))
        c.ok("move_elements", {"element_ids": [S["wA"]], "dx_m": -0.5})
    step("mover un muro interior", p_edit)

    def p_copy_rotate():
        r = c.ok("copy_elements", {"element_ids": [S["wB"]], "dy_m": 1.5})
        S["wB2"] = (r.get("new_ids") or r.get("copied_ids") or r.get("ids") or [None])[0]
        assert S["wB2"], r
        c.ok("rotate_elements", {"element_ids": [S["wB2"]], "center": [7.5, 5.5], "angle_deg": 90})
        c.ok("delete_elements", {"element_ids": [S["wB2"]], "confirm": True})
    step("copiar, girar y borrar un muro", p_copy_rotate)

    def p_height_param():
        p = c.ok("get_element_parameters", {"element_id": S["wA"]})
        params = p["parameters"] if isinstance(p, dict) and "parameters" in p else p
        names = [x["name"] for x in params] if isinstance(params, list) else list(params)
        print("      parametros de muro:", [n for n in names if any(k in n.lower() for k in ("alt", "height", "desfase", "offset", "linea", "location", "base", "top"))][:12])
    step("leer parametros de un muro", p_height_param)

    def p_change_height():
        p = c.ok("get_element_parameters", {"element_id": S["wA"]})
        params = p["parameters"] if isinstance(p, dict) and "parameters" in p else p
        cand = [x["name"] for x in params if x["name"].lower() in ("unconnected height", "altura desconectada")]
        assert cand, "no encuentro el parametro de altura desconectada"
        c.ok("set_parameter", {"element_id": S["wA"], "name": cand[0], "value": "2.5 m"})
        d = c.ok("inspect_element", {"element_id": S["wA"]})
        assert near(d["size_m"][2], 2.5, 0.02), d["size_m"]
        c.ok("set_parameter", {"element_id": S["wA"], "name": cand[0], "value": "2.8 m"})
    step("cambiar la altura de un muro", p_change_height)

    def p_undo():
        n0 = len(t.items(c.ok("get_elements_by_category", {"category": "Walls"})))
        c.ok("delete_elements", {"element_ids": [S["wB"]], "confirm": True})
        n1 = len(t.items(c.ok("get_elements_by_category", {"category": "Walls"})))
        assert n1 == n0 - 1, (n0, n1)
        c.ok("undo_last_action", {})
        n2 = len(t.items(c.ok("get_elements_by_category", {"category": "Walls"})))
        assert n2 == n0, (n0, n2)
    step("borrar y deshacer", p_undo)


    def p_modify_wall():
        c.ok("modify_wall", {"wall_id": S["wB"], "end": [9, 4]})
        d = c.ok("inspect_element", {"element_id": S["wB"]})
        assert near(d["end_m"][0], 9, 0.01) and near(d["length_m"], 4, 0.01), d
        c.ok("modify_wall", {"wall_id": S["wB"], "height_m": 2.5, "base_offset_m": 0.1})
        d = c.ok("inspect_element", {"element_id": S["wB"]})
        assert near(d["size_m"][2], 2.5, 0.03), d["size_m"]
        c.ok("modify_wall", {"wall_id": S["wB"], "end": [10, 4], "height_m": 2.8, "base_offset_m": 0})
        d = c.ok("inspect_element", {"element_id": S["wB"]})
        assert near(d["length_m"], 5, 0.01) and near(d["size_m"][2], 2.8, 0.03), d
        c.fails("modify_wall", {"wall_id": S["wB"]}, contains="nada")
        c.fails("modify_wall", {"wall_id": S["wB"], "start": [5, 4], "end": [5, 4]})
        c.fails("modify_wall", {"wall_id": S["door1"], "height_m": 2})
    step("modificar un muro: alargar/acortar, altura y desfase", p_modify_wall)

    def p_change_type():
        names = [n for n in S["wall_types"] if not n.startswith("CW") and n != "Curtain Wall" and "Stacked" not in n and "Basic" not in n or n.startswith("Generic")]
        assert len(names) >= 2, S["wall_types"]
        c.ok("change_element_type", {"element_ids": [S["wA"]], "type_name": names[1]})
        d = c.ok("inspect_element", {"element_id": S["wA"]})
        assert names[1].lower() in json.dumps(d).lower(), "el tipo no cambio a %s: %s" % (names[1], json.dumps(d)[:300])
        c.fails("change_element_type", {"element_ids": [S["wA"]], "type_name": "NoExisteTipo123"}, contains="NoExisteTipo123")
        c.ok("change_element_type", {"element_ids": [S["wA"]], "type_name": names[0]})
    step("cambiar el tipo de un muro", p_change_type)

    def p_mirror():
        n = eid(c.ok("create_wall", {"level_id": S["L1"], "start": [1, 7], "end": [3, 7], "height_m": 2.8}))
        r = c.ok("mirror_elements", {"element_ids": [n], "axis_start": [5, 0], "axis_end": [5, 8]})
        m = (r.get("new_ids") or r.get("copied_ids") or r.get("ids"))[0]
        d = c.ok("inspect_element", {"element_id": m})
        xs = sorted([d["start_m"][0], d["end_m"][0]])
        assert near(xs[0], 7, 0.01) and near(xs[1], 9, 0.01), d
        c.ok("delete_elements", {"element_ids": [n, m], "confirm": True})
    step("espejo de un muro respecto a un eje", p_mirror)

    def p_ceiling():
        r = c.ok("create_ceiling", {"level_id": S["L1"], "boundary": [[5.1, 0.1], [9.9, 0.1], [9.9, 3.9], [5.1, 3.9]], "offset_m": 2.6})
        assert r["id"] and near(r["area_m2"], 4.8 * 3.8, 0.2), r
    step("cielo raso a 2.60 m", p_ceiling)

    def p_wall_opening():
        r = c.ok("create_wall_opening", {"wall_id": S["ext"][1], "center": [10, 4], "width_m": 1.2, "height_m": 1.0, "sill_m": 1.0})
        assert r["id"], r
    step("vano en un muro (sin puerta)", p_wall_opening)

    def p_floor_holes():
        l3 = eid(c.ok("create_level", {"name": "Nivel 3", "elevation_m": 5.6}))
        r = c.ok("create_floor", {"level_id": l3, "boundary": [[0, 0], [10, 0], [10, 8], [0, 8]], "holes": [[[1, 1], [2.2, 1], [2.2, 5], [1, 5]]]})
        assert near(r["area_m2"], 80 - 1.2 * 4, 0.1), r
        c.fails("create_floor", {"level_id": l3, "boundary": [[0, 0], [10, 0], [10, 8], [0, 8]], "holes": [[[20, 1], [21, 1], [21, 2]]]}, contains="hueco")
        S["L3"] = l3
    step("piso con hueco (area = 80 - 4.8)", p_floor_holes)

    def p_floor_opening():
        r = c.ok("create_floor_opening", {"host_id": S["floor2"], "boundary": [[0.4, 0.9], [1.6, 0.9], [1.6, 4.5], [0.4, 4.5]]})
        assert r["id"], r
    step("hueco para la escalera en el piso del nivel 2", p_floor_opening)

    def p_roofs():
        gable = c.ok("create_roof", {"level_id": S["L3"], "boundary": [[0, 0], [12, 0], [12, 6], [0, 6]], "slope_percent": 20, "sloped_edges": [1, 3]})
        hip = c.ok("create_roof", {"level_id": S["L3"], "boundary": [[20, 0], [32, 0], [32, 6], [20, 6]], "slope_percent": 20})
        zg = c.ok("inspect_element", {"element_id": eid(gable)})["size_m"][2]
        zh = c.ok("inspect_element", {"element_id": eid(hip)})["size_m"][2]
        assert zg > 1.2 and zh < 1.0, "a dos aguas deberia subir ~1.2 m y a cuatro aguas ~0.6 m: dos aguas=%s cuatro aguas=%s" % (zg, zh)
        c.fails("create_roof", {"level_id": S["L3"], "boundary": [[0, 0], [12, 0], [12, 6], [0, 6]], "slope_percent": 20, "sloped_edges": [7]}, contains="sloped_edges")
    step("cubierta a dos aguas vs. a cuatro aguas", p_roofs)

    def p_railing():
        r = c.ok("create_railing", {"level_id": S["L2"], "path": [[0, 0.5], [3, 0.5], [3, 2]]})
        assert r["id"], r
    step("barandal en el nivel 2", p_railing)

    def p_curved():
        w = eid(c.ok("create_wall", {"level_id": S["L1"], "start": [0, 10], "end": [4, 10], "mid": [2, 11.5], "height_m": 2.8}))
        d = c.ok("inspect_element", {"element_id": w})
        assert 5.3 < d["length_m"] < 6.1, d["length_m"]
    step("muro curvo por tres puntos", p_curved)

    def p_flip():
        r = c.ok("flip_element", {"element_id": S["door1"], "hand": True})
        assert r["hand_flipped"] is True, r
        r = c.ok("flip_element", {"element_id": S["door1"], "hand": True, "facing": True})
        assert r["hand_flipped"] is False and r["facing_flipped"] is True, r
        c.fails("flip_element", {"element_id": S["door1"]}, contains="hand")
    step("voltear la apertura y la cara de una puerta", p_flip)

    def p_curtain():
        r = c.ok("create_curtain_wall", {"level_id": S["L1"], "start": [12, 0], "end": [18, 0], "height_m": 3, "columns": 3, "rows": 2})
        print("      muro cortina 3x2:", r)
        assert r["panels"] == 6 and r["vertical_lines"] == 2 and r["horizontal_lines"] == 1, "3 columnas x 2 filas = 6 paneles (2 lineas verticales, 1 horizontal): %s" % r
        r6 = c.ok("create_curtain_wall", {"level_id": S["L1"], "start": [12, 8], "end": [12, 14], "height_m": 3, "columns": 6, "rows": 4})
        assert r6["panels"] == 24, r6
        r1 = c.ok("create_curtain_wall", {"level_id": S["L1"], "start": [12, 2], "end": [14, 2]})
        assert r1["panels"] == 1, r1
        d = c.ok("inspect_element", {"element_id": r["id"]})
        assert near(d["length_m"], 6, 0.02) and near(d["size_m"][2], 3, 0.05), d
        c.fails("create_curtain_wall", {"level_id": S["L1"], "start": [12, 4], "end": [14, 4], "wall_type": "Generic - 200mm"}, contains="no es un tipo de muro cortina")
        c.fails("create_curtain_wall", {"level_id": S["L1"], "start": [12, 4], "end": [12.1, 4]}, contains="corto")
        cw = [n for n in S["wall_types"] if n in ("Storefront", "Exterior Glazing")]
        assert cw, S["wall_types"]
        for nm in cw:
            r2 = c.ok("create_curtain_wall", {"level_id": S["L1"], "start": [12, 16], "end": [16, 16], "height_m": 3, "wall_type": nm})
            print("      tipo con rejilla y montantes propios (%s): %d paneles" % (nm, r2["panels"]))
            assert r2["panels"] >= 1, r2
    step("muro cortina con rejilla 3x2 (6 paneles)", p_curtain)

    def stair_ok(r, label):
        assert abs(r["risers"] * r["riser_mm"] - 2800) < 25, "%s: contrahuellas x altura no suman 2.80 m: %s" % (label, r)
        assert sum(x["risers"] for x in r["runs"]) == r["risers"], "%s: los tramos no suman las contrahuellas: %s" % (label, r)
        w = json.dumps(c.ok("get_warnings", {})).lower()
        bad = [x for x in w.split('"') if "escalera" in x or "stair" in x]
        assert not bad, "%s: advertencias de Revit sobre la escalera: %s" % (label, bad[:2])

    def p_stairs_L():
        r = c.ok("create_stairs_path", {"base_level_id": S["L1"], "top_level_id": S["L2"], "path": [[20, 0], [20, 4.5], [24, 4.5]], "width_m": 1.0})
        print("      escalera en L:", json.dumps(r)[:420])
        stair_ok(r, "L")
        assert r["shape"] == "L" and len(r["runs"]) == 2, r
        S["stairL"] = r["id"]
    step("escalera en L con descanso", p_stairs_L)

    def p_stairs_rail():
        # recta que sube hacia +x: la izquierda es +y
        tipos = [q["name"] for q in t.items(c.ok("list_types", {"category": "Stairs", "limit": 50}))]
        r = c.ok("create_stairs", {"base_level_id": S["L1"], "top_level_id": S["L2"], "start": [20, -4], "end": [24.2, -4], "width_m": 1.0, "stairs_type": tipos[0]})
        assert r["type"] == tipos[0], (r, tipos)
        assert sorted(x["side"] for x in r["railings"]) == ["left", "right"], r      # Revit los pone solo
        c.fails("create_stairs_railing", {"stairs_id": r["id"]}, contains="ya tiene barandal")
        q = c.ok("create_stairs_railing", {"stairs_id": r["id"], "side": "left", "replace": True, "railing_type": "900mm"}); print("      barandal izquierdo:", json.dumps(q)[:300])
        assert len(q["railings"]) == 1 and q["omitted"] == 1 and q["railings"][0]["side"] == "left" and q["railings"][0]["type"] == "900mm", q
        d = c.ok("inspect_element", {"element_id": q["railings"][0]["id"]}); assert d["size_m"][2] > 2.5, d
        c.fails("create_stairs_railing", {"stairs_id": S["door1"]}, contains="no es una escalera")
        c.fails("create_stairs", {"base_level_id": S["L1"], "top_level_id": S["L2"], "start": [20, -7], "end": [24, -7], "stairs_type": "no existe"}, contains="tipo de escalera")
        q = c.ok("create_stairs_railing", {"stairs_id": S["stairL"], "replace": True}); assert sorted(x["side"] for x in q["railings"]) == ["left", "right"], q
    step("barandal de escalera por lado y tipo de escalera", p_stairs_rail)

    def p_stairs_U():
        r = c.ok("create_stairs_path", {"base_level_id": S["L1"], "top_level_id": S["L2"], "path": [[27, 0], [27, 3.5], [28.5, 3.5], [28.5, 0]], "width_m": 1.2})
        print("      escalera en U:", json.dumps(r)[:420])
        stair_ok(r, "U")
        assert r["shape"] == "U", r
    step("escalera en U con descanso", p_stairs_U)

    def p_stairs_up():
        r = c.ok("create_stairs_path", {"base_level_id": S["L2"], "top_level_id": S["L3"], "path": [[30, 0], [30, 4.5], [34, 4.5]], "width_m": 1.0})
        print("      escalera en L, nivel 2 -> 3:", json.dumps(r)[:300])
        stair_ok(r, "L2-L3")
    step("escalera con descanso arrancando en el nivel 2 (cota base distinta de cero)", p_stairs_up)

    def p_stairs_err():
        c.fails("create_stairs_path", {"base_level_id": S["L1"], "top_level_id": S["L2"], "path": [[0, 0], [0, 3], [3, 2]]}, contains="90 grados")
        c.fails("create_stairs_path", {"base_level_id": S["L1"], "top_level_id": S["L2"], "path": [[0, 0], [0, 3], [1, 3], [1, 0]], "width_m": 1.2}, contains="al menos el ancho")
        c.fails("create_stairs_path", {"base_level_id": S["L1"], "top_level_id": S["L2"], "path": [[0, 0], [0, 3], [1.5, 3], [2.5, 1]]}, contains="paralelo")
        c.fails("create_stairs_path", {"base_level_id": S["L2"], "top_level_id": S["L1"], "path": [[0, 0], [0, 3], [3, 3]]}, contains="por encima")
    step("escaleras con descanso: errores claros", p_stairs_err)

    def p_review():
        r = c.ok("review_model", {})
        print("      revision:", json.dumps(r)[:400])
    step("revision automatica del modelo", p_review)

    t.close_all(c)
    if fails:
        print("\n%d FALLO(S): %s" % (len(fails), fails)); return 1
    print("\nTODO OK"); return 0


if __name__ == "__main__":
    sys.exit(main())
