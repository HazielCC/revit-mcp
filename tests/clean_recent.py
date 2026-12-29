"""Quita de 'Recientes' de Revit SOLO las entradas de los proyectos temporales de las pruebas
(carpetas ...\\Temp\\revit_mcp_it_* y familias reg_<numero>.rfa de regresion_live) y borra esas carpetas. No toca ningun otro archivo.

Uso:  python tests/clean_recent.py      (con Revit CERRADO: Revit reescribe Revit.ini al salir)
Hace antes una copia: Revit.ini.bak_antes_limpieza_mcp
"""
import glob, os, re, shutil, subprocess, sys, tempfile


def revit_running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq Revit.exe"], capture_output=True, text=True).stdout
    return "Revit.exe" in out


def main():
    if revit_running():
        print("Cierra Revit primero (reescribe Revit.ini al salir)."); return 2
    tmp = tempfile.gettempdir()
    mine = os.path.join(tmp, "revit_mcp_it_").lower()
    reg = re.compile(re.escape(os.path.join(os.path.expanduser("~"), ".revit-mcp", "families", "reg_")) + r"\d+\.rfa", re.I)
    for ini in glob.glob(os.path.join(os.environ["APPDATA"], "Autodesk", "Revit", "Autodesk Revit *", "Revit.ini")):
        raw = open(ini, "rb").read()
        enc = "utf-16" if raw[:2] in (b"\xff\xfe", b"\xfe\xff") else "utf-8-sig" if raw[:3] == b"\xef\xbb\xbf" else "utf-8"
        text = raw.decode(enc)
        nl = "\r\n" if "\r\n" in text else "\n"
        out, files, in_sec, at, removed = [], [], False, -1, 0
        for line in text.split(nl):
            if line.startswith("["):
                in_sec = line.strip() == "[Recent File List]"
                if in_sec:
                    out.append(line); at = len(out); continue
            if in_sec and line.startswith("File") and "=" in line and line.split("=")[0][4:].isdigit():
                p = line.split("=", 1)[1]
                if p.lower().startswith(mine) or reg.fullmatch(p):
                    removed += 1
                else:
                    files.append(p)
                continue
            out.append(line)
        if not removed:
            print("%s: nada que quitar" % ini); continue
        shutil.copy2(ini, ini + ".bak_antes_limpieza_mcp")
        out[at:at] = ["File%d=%s" % (i + 1, p) for i, p in enumerate(files)]
        data = nl.join(out)
        with open(ini, "wb") as fh:
            if enc == "utf-16":
                fh.write(b"\xff\xfe")
                fh.write(data.encode("utf-16-le"))
            else:
                fh.write(data.encode(enc))
        print("%s: %d entradas quitadas, %d conservadas" % (ini, removed, len(files)))
    for d in glob.glob(os.path.join(tmp, "revit_mcp_it_*")):
        shutil.rmtree(d, ignore_errors=True)
    return 0


if __name__ == "__main__":
    sys.exit(main())
