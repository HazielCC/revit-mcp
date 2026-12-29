"""Regresion viva de los errores corregidos el 2026-12-26. Requiere Revit abierto con el add-in y SIN documentos.
Crea 1 proyecto y 1 familia temporales. Despues: cerrar Revit y python tests/clean_recent.py."""
import glob, json, os, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

TEMPLATE = r"C:\ProgramData\Autodesk\RVT 2025\Templates\English\DefaultMetric.rte"
fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:900]))


def near(a, b, msg, tol=0.005):
    t.check(abs(a - b) <= tol, "%s: %s, se esperaba %s" % (msg, a, b))


def main():
    c = t.Client(timeout=200)
    err, text, _ = c.call("get_context")
    if err or json.loads(text)["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    c.ok("create_project", {"path": os.path.join(t.TMP, "regresion.rvt"), "template": TEMPLATE})
    S = {}
    nl = lambda: len(t.items(c.ok("list_levels")))
    zmin = lambda i: c.ok("inspect_element", {"element_id": i})["location_m"][2]

    def muros():
        S["L1"] = sorted(t.items(c.ok("list_levels")), key=lambda x: x["elevation_m"])[0]["id"]
        S["L2"] = c.ok("create_level", {"elevation_m": 3.5, "name": "Regresion N2"})["id"]
        tipo = next(w["name"] for w in t.items(c.ok("list_wall_types")) if w["kind"] == "Basic")
        S["muro"] = c.ok("create_wall", {"level_id": S["L2"], "start": [0, 0], "end": [6, 0], "wall_type": tipo})
        near(S["muro"]["height_m"], 3.0, "altura con wall_type")
        near(c.ok("create_wall", {"level_id": S["L1"], "start": [0, 9], "end": [6, 9]})["height_m"], 3.0, "altura sin wall_type")
    step("create_wall sin height_m mide 3 m", muros)

    def unidades():
        w = S["muro"]["id"]
        prms = c.ok("get_element_parameters", {"element_id": w})["parameters"]
        name = next(p["name"] for p in prms if p["name"] in ("Unconnected Height", "Altura desconectada"))
        c.ok("set_parameter", {"element_id": w, "name": name, "value": 2750})      # plantilla metrica: milimetros
        near(c.ok("modify_wall", {"wall_id": w, "base_offset_m": 0})["height_m"], 2.75, "2750 como numero")
    step("set_parameter: un numero va en unidades del proyecto", unidades)

    def simular():
        base = nl()
        err, text, notes = c.call("create_level", {"elevation_m": 20, "name": "Fantasma", "dry_run": True})
        t.check(not err and "change_set" not in (notes or ""), "dry_run informa cambios: %s" % notes)
        t.check(nl() == base, "dry_run dejo un nivel")
        c.ok("create_level", {"elevation_m": 21, "name": "Real"})
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(nl() == base, "undo no aplico")
        c.ok("create_level", {"elevation_m": 22, "name": "Simulado"  , "dry_run": True})
        c.fails("undo_last_action", None, "no fue una accion")                      # lo ultimo real ya se deshizo
        c.fails("batch_execute", {"operations": [{"tool": "create_level", "arguments": {"elevation_m": 23}},
                                                 {"tool": "create_level", "arguments": {"elevation_m": 24, "name": "Regresion N2"}}]})
        c.fails("undo_last_action", None, "no fue una accion")
    step("simular o fallar un lote no habilita deshacer trabajo ajeno", simular)

    def imagen():
        base = nl()
        plan = next(v["id"] for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan")
        c.ok("create_level", {"elevation_m": 25, "name": "Antes de imagen"})
        c.ok("export_view_image", {"view_id": plan})
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(nl() == base, "undo tras exportar imagen no aplico")
    step("exportar una imagen no impide deshacer", imagen)

    def ventana():
        r = c.ok("create_opening_family", {"kind": "window", "name": "reg_%d" % int(time.time()), "sizes": [{"width_m": 1.0, "height_m": 1.0}]})
        S["rfa"] = r["file"]
        i = c.ok("place_family_instance", {"type_id": list(r["types"].values())[0], "level_id": S["L2"], "point": [3, 0],
                                           "host_id": S["muro"]["id"], "elevation_m": 0.9})
        near(zmin(i["id"]), 4.4, "z de la ventana en el nivel 2 (3.5 + 0.9)", 0.02)
    step("ventana en un nivel alto queda a su altura", ventana)

    def columna():
        r = c.ok("list_types", {"category": "Columns"})["types"] or c.ok("list_types", {"category": "StructuralColumns"})["types"]
        if not r:
            print("      (la plantilla no trae columnas: sin comprobar)"); return
        i = c.ok("create_column", {"level_id": S["L2"], "point": [3, 3], "type_id": r[0]["id"]})
        box = c.ok("get_element_parameters", {"element_id": i["id"]})["parameters"]
        off = next(p["value"] for p in box if p["name"] in ("Base Offset", "Desfase de base"))
        t.check(str(off).split()[0].replace(",", ".") in ("0", "0.0", "0.00"), "desfase de base = %s" % off)
    step("columna en un nivel alto sin doble desfase", columna)

    def material():
        c.ok("create_material", {"name": "Reg vidrio", "color": [1, 2, 3], "transparency": 60})
        c.ok("create_material", {"name": "Reg vidrio", "color": [4, 5, 6], "update": True})
        m = c.ok("list_materials", {"query": "Reg vidrio"})["materials"][0]
        t.check(m["transparency"] == 60 and m["color"] == [4, 5, 6], str(m))
        c.fails("create_material", {"name": "Reg malo", "color": [1, 1, 1], "cut_pattern": "no existe xyz"}, "patron")
    step("create_material conserva la transparencia y avisa si el patron no existe", material)

    def cubierta():
        r = c.ok("create_roof", {"level_id": S["L2"], "boundary": [[20, 0], [30, 0], [30, 6], [20, 6]]})
        near(r["area_m2"], 60, "area de cubierta plana 10 x 6", 0.5)
        r = c.ok("create_roof", {"level_id": S["L2"], "boundary": [[40, 0], [50, 0], [50, 6], [40, 6]], "slope_percent": 25, "offset_m": 0.3})
        near(r["area_m2"], 61.8, "area de cubierta al 25 %", 0.5)
    step("create_roof informa el area real", cubierta)

    def parametro():
        # el nombre queda en ~/.revit-mcp/shared_parameters_mcp.txt: uno nuevo por corrida para partir de cero
        name = "Reg %d" % int(time.time())
        c.ok("add_project_parameter", {"name": name, "categories": ["Walls"], "type": "text", "dry_run": True})   # simulado: el proyecto no lo conserva, el archivo de definiciones si
        c.ok("add_project_parameter", {"name": name, "categories": ["Walls"], "type": "length"})
        c.ok("set_parameter", {"element_id": S["muro"]["id"], "name": name, "value": 1500})
        p = next(x for x in c.ok("get_element_parameters", {"element_id": S["muro"]["id"]})["parameters"] if x["name"] == name)
        t.check(p.get("storage_type", p.get("storage", "Double")) == "Double" and str(p["value"]).split()[0].startswith("1500"), "no quedo como longitud: %s" % p)
        c.fails("set_parameter", {"element_id": S["muro"]["id"], "name": name, "value": "texto libre"})
    step("add_project_parameter respeta el tipo aunque el nombre se haya usado con otro", parametro)

    def destino():
        carpeta = os.path.join(os.path.expanduser("~"), ".revit-mcp", "exports")
        cuenta = lambda: len([f for f in os.listdir(carpeta) if f.startswith("revit_mcp_view_")]) if os.path.isdir(carpeta) else 0
        plan = next(v["id"] for v in t.items(c.ok("list_views")) if v["type"] == "FloorPlan")
        ok = os.path.join(t.TMP, "nueva", "vista.png")
        c.ok("export_view_image", {"view_id": plan, "save_to": ok})
        t.check(os.path.getsize(ok) > 0, "no guardo la imagen")
        n = cuenta()
        c.fails("export_view_image", {"view_id": plan, "save_to": ok}, "Ya existe")
        c.fails("export_view_image", {"view_id": plan, "save_to": "relativa.png"})
        c.fails("export_view_image", {"view_id": plan, "save_to": os.path.join(t.TMP, "vista.jpg")})
        t.check(cuenta() == n, "quedaron %d imagenes sueltas" % (cuenta() - n))
    step("export_view_image valida save_to antes de exportar", destino)

    def bloque():
        tpl = c.ok("list_family_templates", {"query": "generic"})["templates"] or c.ok("list_family_templates", {"query": "gen"})["templates"]
        tpl = min(tpl, key=lambda x: len(x["name"]))
        c.ok("create_family", {"path": os.path.join(t.TMP, "reg_bloque.rfa"), "template": tpl["path"]})
        c.ok("add_family_parameter", {"name": "Largo", "value": 1})
        for base, z in ((-0.1, 0.1), (-0.3, 0.1), (0, 0.2), (0.5, 0.2)):
            r = c.ok("add_family_block", {"size": {"x": "Largo", "y": 0.5, "z": z}, "base": base})
            near(r["center_m"][2], base + z / 2, "centro z con base %s" % base)
            near(r["size_m"][2], z, "alto con base %s" % base)
    step("add_family_block bajo, hasta y sobre z = 0", bloque)

    t.close_all(c)
    if S.get("rfa") and os.path.basename(S["rfa"]).startswith("reg_"):
        for f in glob.glob(S["rfa"][:-4] + "*.rfa"):      # familia creada por esta misma prueba y sus copias .0001
            os.remove(f)
    print("\nTODO OK" if not fails else "\n%d FALLO(S): %s" % (len(fails), fails))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
