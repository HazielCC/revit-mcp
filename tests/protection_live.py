"""Prueba viva minima de la proteccion (2 proyectos temporales): undo_last_action, backup_project y la exigencia de
copia previa. Despues: cerrar Revit y ejecutar python tests/clean_recent.py.  Uso: python tests/protection_live.py"""
import json, os, shutil, sys, time
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import integration_live as t

fails = []


def step(name, fn):
    try:
        fn(); print("OK    " + name)
    except Exception as e:
        fails.append(name); print("FALLO %s\n      %s" % (name, str(e)[:400]))


def main():
    c = t.Client()
    ctx = c.call("get_context")
    if ctx[0] or json.loads(ctx[1])["documents"]:
        print("Hace falta Revit abierto y sin documentos."); return 2
    A = t.new_project(c, "proteccion_a")
    L = t.level_id(c)
    nl = lambda: len(t.items(c.ok("list_levels")))
    nw = lambda: c.ok("get_elements_by_category", {"category": "Walls"})["total"]

    def undo_simple():
        base = nl()
        c.ok("create_level", {"elevation_m": 11, "name": "Para deshacer"})
        t.check(nl() == base + 1, "no se creo")
        r = c.ok("undo_last_action"); t.check(r["undo_requested"], "sin confirmacion")
        time.sleep(2.5)
        t.check(nl() == base, "el nivel sigue ahi tras deshacer (%d vs %d)" % (nl(), base))
    step("undo deshace la ultima accion del MCP", undo_simple)
    step("segundo undo seguido se niega", lambda: c.fails("undo_last_action", None, "no fue una accion"))

    def undo_batch():
        b0, l0 = nw(), nl()
        ops = [{"tool": "create_level", "arguments": {"elevation_m": 12, "name": "Batch undo"}},
               {"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [0, 0], "end": [3, 0]}},
               {"tool": "create_wall", "arguments": {"level_id": "$0.id", "start": [3, 0], "end": [3, 3]}}]
        c.ok("batch_execute", {"operations": ops})
        t.check(nw() == b0 + 2 and nl() == l0 + 1, "batch no aplicado")
        c.ok("undo_last_action"); time.sleep(2.5)
        t.check(nw() == b0 and nl() == l0, "UN solo undo debe deshacer TODO el batch (muros %d/%d, niveles %d/%d)" % (nw(), b0, nl(), l0))
    step("un solo undo deshace un batch completo", undo_batch)

    def undo_sin_mcp():
        c.fails("undo_last_action", None, "no fue una accion")
    step("sin accion previa del MCP no deshace", undo_sin_mcp)

    c.ok("close_project", {"confirm": True, "save": False}); time.sleep(6)
    B = os.path.join(t.TMP, "proteccion_b.rvt")
    shutil.copy(A, B)                      # un proyecto "que ya existia en disco"
    c.ok("open_project", {"path": B})

    def exige_copia():
        c.fails("create_level", {"elevation_m": 5}, "backup_project")
        c.fails("batch_execute", {"operations": [{"tool": "create_level", "arguments": {"elevation_m": 5}}]}, "backup_project")
        c.fails("set_parameter", {"element_id": 1, "name": "Comentarios", "value": "x"}, "backup_project")
        c.fails("delete_elements", {"element_ids": [1], "confirm": True}, "backup_project")
        t.check(c.ok("list_levels"), "las lecturas no deben exigir copia")
    step("proyecto existente: escribir exige backup_project (lecturas no)", exige_copia)

    def hace_copia():
        r = c.ok("backup_project")
        t.check(os.path.isfile(r["backup_path"]), "no existe la copia")
        t.check(os.path.getsize(r["backup_path"]) == os.path.getsize(B), "tamano distinto")
        t.check(os.path.basename(os.path.dirname(r["backup_path"])) == "_mcp_backups", "carpeta por defecto")
        t.check(os.path.getsize(B) > 0, "original intacto")
        r2 = c.ok("backup_project")
        t.check(r2["backup_path"] != r["backup_path"], "no debe sobrescribir una copia previa")
        c.fails("backup_project", {"folder": "relativa\\x"})
        c.fails("backup_project", {"folder": "\\\\servidor\\share"})
    step("backup_project copia sin sobrescribir y valida rutas", hace_copia)

    step("tras la copia ya se puede escribir", lambda: t.check(c.ok("create_level", {"elevation_m": 6})["id"], "create_level"))
    c.ok("close_project", {"confirm": True, "save": False}); time.sleep(6)
    shutil.rmtree(t.TMP, ignore_errors=True)
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    print("Ahora: cierra Revit y ejecuta python tests/clean_recent.py")
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
