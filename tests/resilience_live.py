"""Resiliencia: Revit se cae (cierre brusco) y vuelve, con el MISMO servidor MCP vivo todo el tiempo.

Uso:  python tests/resilience_live.py     (Revit abierto con el add-in y SIN documentos)
Mata el proceso Revit.exe (cierre brusco, sin guardar): solo usalo con Revit sin trabajo tuyo abierto.
Despues espera hasta 5 min a que Revit vuelva a abrirse (abrelo tu o pidele a Claude) y comprueba que el
mismo servidor se reconecta solo. Sale con codigo 1 si algo falla.
"""
import json, os, subprocess, sys, time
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

    step("antes de la caida responde", lambda: t.check(not c.call("get_context")[0], "get_context fallo"))

    subprocess.run(["powershell", "-NoProfile", "-Command", "Stop-Process -Name Revit -Force"], check=False)
    time.sleep(4)

    def caido():
        t0 = time.time()
        err, text, _ = c.call("get_context")
        t.check(err, "deberia dar error con Revit caido")
        t.check("Revit" in text and "traceback" not in text.lower(), "mensaje poco claro: " + text[:200])
        t.check(time.time() - t0 < 15, "tardo %.1fs en avisar" % (time.time() - t0))
    step("Revit caido -> error claro y rapido", caido)

    def caido_escritura():
        err, text, _ = c.call("create_level", {"elevation_m": 3})
        t.check(err, "una escritura con Revit caido debe fallar, no 'perderse'")
    step("escritura con Revit caido falla", caido_escritura)
    step("el servidor MCP sigue vivo", lambda: t.check(c.p.poll() is None, "el servidor murio"))

    print("\n>>> Abre Revit 2025 ahora (esperando hasta 5 min)...", flush=True)
    t0 = time.time(); back = False
    while time.time() - t0 < 300:
        try:
            if not c.call("get_context")[0]:
                back = True; break
        except Exception:
            pass
        time.sleep(3)
    step("el mismo servidor se reconecta solo al volver Revit", lambda: t.check(back, "no se reconecto en 5 min"))

    if back:
        def usable():
            path = t.new_project(c, "tras_caida")
            t.check(c.ok("create_level", {"elevation_m": 9.5}), "create_level")
            t.close_all(c)
        step("tras reconectar se puede trabajar y cerrar", usable)
    t.close_all(c) if back else None
    c.close()
    print("\n%s" % ("TODO OK" if not fails else "HAY FALLOS: " + ", ".join(fails)))
    return 1 if fails else 0


if __name__ == "__main__":
    sys.exit(main())
