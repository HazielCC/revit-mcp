"""familykit: piezas reutilizables para modelar familias de Revit con calidad a traves del MCP.

Genera listas de operaciones para `batch_execute` (una sola llamada, rapido) con:
  - tapizados con cantos suaves y corona (cojines, brazos, respaldos, bases),
  - perfiles dibujados en ALZADO (front/side) para siluetas curvas,
  - patas conicas, jaladeras, zoclos,
  - una paleta de materiales con nombres consistentes,
y ayuda a construir, cargar y REVISAR (renders desde 3 angulos) la familia.

Convencion de ejes de la familia (mobiliario): origen en una esquina trasera, x = ancho, y = fondo hacia el frente
(el mueble MIRA hacia +y), z = altura. Todo en metros.

Uso tipico:
    import sys; import os; _here = os.path.dirname(os.path.abspath(__file__)); sys.path.insert(0, os.path.join(_here, "..", "tools")); sys.path.insert(0, os.path.join(_here, "..", "tests"))
    import familykit as fk, integration_live as t
    k = fk.Kit("Sillon 2 plazas")
    k.upholstered(0, 1.6, 0, 0.9, 0.0, 0.40, mat=fk.MAT["tela_gris"])
    fk.build(t.Client(), r"C:\\ruta\\Sillon.rfa", k, load_into="Mi proyecto")
    fk.review(t.Client(), "Sillon", r"C:\\ruta\\revision")
"""
import json
import math
import os

# ---------------------------------------------------------------- materiales
MAT = {
    "tela_gris": {"name": "Tela algodon-poliester gris claro", "color": [196, 196, 194]},
    "tela_gris_cojin": {"name": "Tela algodon-poliester gris claro cojin", "color": [212, 212, 210]},
    "tela_lino_arena": {"name": "Tela lino arena", "color": [214, 204, 188]},
    "tela_carbon": {"name": "Tela lino gris carbon", "color": [112, 112, 110]},
    "metal_negro": {"name": "Metal negro mate", "color": [30, 30, 30]},
    "acero": {"name": "Acero inoxidable cepillado", "color": [178, 180, 182]},
    "roble": {"name": "Madera roble natural", "color": [196, 160, 112]},
    "nogal": {"name": "Madera nogal", "color": [110, 76, 50]},
    "laca_blanca": {"name": "Laca blanca mate", "color": [238, 238, 234]},
    "cuarzo": {"name": "Cuarzo blanco", "color": [236, 234, 228]},
}

# ------------------------------------------------- medidas de referencia (m)
# Rangos habituales de catalogos (Castlery, Wayfair, West Elm, Omhu...). Usalos para validar proporciones.
DIM = {
    "sofa_2p": {"ancho": (1.40, 1.80), "fondo": (0.80, 0.95), "alto": (0.75, 0.95), "asiento_h": (0.42, 0.46),
                "asiento_fondo": (0.50, 0.63), "brazo_h": (0.55, 0.70), "respaldo_h": (0.76, 0.91)},
    "sofa_3p": {"ancho": (1.80, 2.30), "fondo": (0.85, 1.00), "alto": (0.75, 0.95), "asiento_h": (0.42, 0.46)},
    "comedor_silla": {"asiento_h": (0.44, 0.47), "alto": (0.78, 0.90), "ancho": (0.42, 0.55)},
    "mesa_comedor": {"alto": (0.74, 0.76), "por_persona": (0.60, 0.70)},
    "cocina_base": {"alto": (0.90, 0.92), "fondo": (0.58, 0.62), "zoclo": (0.10, 0.15)},
    "cocina_alta": {"fondo": (0.30, 0.37), "h_desde_cubierta": (0.50, 0.60)},
    "cama_matrimonial": {"ancho": (1.35, 1.40), "largo": (1.90, 2.00), "alto_colchon": (0.50, 0.60)},
    "circulacion": {"paso_min": (0.75, 0.90), "frente_sofa_tv": (2.0, 3.0)},
}


def check_dims(kind, **vals):
    """Devuelve avisos para medidas fuera de rango: check_dims('sofa_2p', ancho=1.6, asiento_h=0.45)."""
    ref = DIM.get(kind, {})
    out = []
    for k, v in vals.items():
        if k in ref and not (ref[k][0] - 1e-6 <= v <= ref[k][1] + 1e-6):
            out.append("%s.%s = %.3f fuera de %s" % (kind, k, v, ref[k]))
    return out


# ------------------------------------------------------------ geometria 2D
def rrect(x0, x1, y0, y1, r=0.0):
    """Perfil rectangular con esquinas redondeadas por arcos reales (fillet del MCP)."""
    r = max(0.0, min(r, (x1 - x0) / 2 - 0.003, (y1 - y0) / 2 - 0.003))
    p = {"shape": "rectangle", "width_m": round(x1 - x0, 4), "depth_m": round(y1 - y0, 4),
         "center": [round((x0 + x1) / 2, 4), round((y0 + y1) / 2, 4)]}
    if r > 0.002:
        p["fillet_m"] = round(r, 4)
    return p


def poly(points, fillet=0.0):
    p = {"shape": "polygon", "points": [[round(a, 4), round(b, 4)] for a, b in points]}
    if fillet > 0:
        p["fillet_m"] = round(fillet, 4)
    return p


def arc_pts(cx, cy, r, a0, a1, n=8):
    """Puntos de un arco (grados) para armar siluetas curvas en un poligono."""
    return [(cx + r * math.cos(math.radians(a0 + (a1 - a0) * i / n)), cy + r * math.sin(math.radians(a0 + (a1 - a0) * i / n)))
            for i in range(n + 1)]


# ------------------------------------------------------------------ el kit
class Kit:
    """Acumula operaciones para batch_execute. Cada metodo devuelve self para encadenar."""

    def __init__(self, type_name=None):
        self.ops = []
        if type_name:
            self.ops.append({"tool": "add_family_type", "arguments": {"name": type_name}})

    # primitivas -----------------------------------------------------------
    def extrude(self, profile, z0, z1, mat=None, solid=True):
        a = {"profile": profile, "base_m": round(z0, 4), "height_m": round(z1 - z0, 4)}
        if mat: a["material"] = mat
        if not solid: a["solid"] = False
        self.ops.append({"tool": "add_family_extrusion", "arguments": a})
        return self

    def extrude_front(self, points_xz, y0, y1, mat=None, fillet=0.0, solid=True):
        """Silueta vista DE FRENTE (puntos [x, z]) extruida en fondo de y0 a y1. Brazos curvos, patas en arco."""
        a = {"plane": "front", "profile": poly(points_xz, fillet), "base_m": round(y0, 4), "height_m": round(y1 - y0, 4)}
        if mat: a["material"] = mat
        if not solid: a["solid"] = False
        self.ops.append({"tool": "add_family_extrusion", "arguments": a})
        return self

    def extrude_side(self, points_yz, x0, x1, mat=None, fillet=0.0, solid=True):
        """Silueta vista DE LADO (puntos [y, z]) extruida a lo ancho de x0 a x1. Cojines con corona, respaldos inclinados."""
        a = {"plane": "side", "profile": poly(points_yz, fillet), "base_m": round(x0, 4), "height_m": round(x1 - x0, 4)}
        if mat: a["material"] = mat
        if not solid: a["solid"] = False
        self.ops.append({"tool": "add_family_extrusion", "arguments": a})
        return self

    def blend(self, bottom, top, z0, z1, mat=None):
        a = {"bottom": bottom, "top": top, "base_m": round(z0, 4), "height_m": round(z1 - z0, 4)}
        if mat: a["material"] = mat
        self.ops.append({"tool": "add_family_blend", "arguments": a})
        return self

    # piezas compuestas --------------------------------------------------------
    def upholstered(self, x0, x1, y0, y1, z0, z1, r=0.04, soft=0.015, crown=0.03, mat=None):
        """Volumen tapizado: canto inferior suave + cuerpo con esquinas redondeadas + corona superior."""
        r = min(r, (x1 - x0) / 2 - soft - 0.005, (y1 - y0) / 2 - soft - 0.005)
        lo, hi = z0 + min(0.015, (z1 - z0) / 4), z1 - min(crown, (z1 - z0) / 3)
        self.blend(rrect(x0 + soft / 2, x1 - soft / 2, y0 + soft / 2, y1 - soft / 2, r), rrect(x0, x1, y0, y1, r), z0, lo, mat)
        self.extrude(rrect(x0, x1, y0, y1, r), lo, hi, mat)
        self.blend(rrect(x0, x1, y0, y1, r), rrect(x0 + soft * 2, x1 - soft * 2, y0 + soft * 2, y1 - soft * 2, r), hi, z1, mat)
        return self

    def seat_cushion(self, x0, x1, y0, y1, z0, thick=0.15, mat=None):
        """Cojin de asiento: perfil lateral abombado (mas alto al centro), extruido a lo ancho con cantos suaves."""
        # Sin fillet global: en la corona los vertices son casi colineales y daria arcos diminutos. Las esquinas se
        # redondean con puntos de arco explicitos (frente con radio mayor, como un cojin real).
        d, rf, rb = y1 - y0, min(0.045, thick * 0.45), 0.02
        hc = z0 + thick * 0.88                                   # altura del canto (la corona sube al centro)
        pts = arc_pts(y1 - rf, z0 + rf, rf, -90, 0, 4)[:-1]       # canto frontal inferior
        pts += arc_pts(y1 - rf, hc - rf, rf, 0, 90, 4)[:-1]       # canto frontal superior
        pts += [(y0 + d * f, z0 + thick * (0.88 + 0.12 * math.sin(math.pi * f))) for f in (0.85, 0.65, 0.5, 0.35, 0.15)]
        pts += arc_pts(y0 + rb, hc - rb, rb, 90, 180, 3)[:-1]     # canto trasero
        pts += [(y0, z0 + 0.005), (y0 + 0.005, z0)]
        return self.extrude_side(pts, x0, x1, mat)

    def back_cushion(self, x0, x1, y_back, z0, z1, thick_bottom=0.20, thick_top=0.13, lean=0.06, mat=None):
        """Cojin de respaldo suelto e inclinado (perfil lateral con panza), cantos redondeados."""
        yb0, yb1 = y_back, y_back + thick_bottom
        yt0, yt1 = y_back - lean, y_back - lean + thick_top
        zm = (z0 + z1) / 2
        pts = [(yb0, z0), (yb1, z0), ((yb1 + yt1) / 2 + 0.025, zm), (yt1, z1), (yt0, z1), ((yb0 + yt0) / 2, zm)]
        return self.extrude_side(pts, x0, x1, mat, fillet=0.045)

    def leg_tapered(self, x, y, h, r_bottom=0.016, r_top=0.025, mat=None):
        return self.blend({"shape": "circle", "radius_m": r_bottom, "center": [x, y]},
                          {"shape": "circle", "radius_m": r_top, "center": [x, y]}, 0, h, mat or MAT["metal_negro"])

    def bar_handle(self, x0, x1, y, z, depth=0.03, d=0.012, mat=None):
        """Jaladera de barra horizontal (vista de frente) en el frente y, saliendo hacia +y."""
        m = mat or MAT["acero"]
        self.extrude_front([(x0, z - d / 2), (x1, z - d / 2), (x1, z + d / 2), (x0, z + d / 2)], y + depth - d, y + depth, m, fillet=d / 2.2)
        for xx in (x0 + 0.01, x1 - 0.01 - d):
            self.extrude(rrect(xx, xx + d, y, y + depth, d / 3), z - d / 2, z + d / 2, m)
        return self


# ------------------------------------------------------------ construir/revisar
def build(c, rfa, kit, template="Mobiliario mÃ©trico", load_into=None, overwrite=False):
    """Crea el .rfa (si no existe), aplica el kit en un solo batch, guarda y opcionalmente carga en un proyecto."""
    out = {}
    if not os.path.exists(rfa):
        out["create"] = c.ok("create_family", {"path": rfa, "template": template}).get("title")
    r = c.ok("batch_execute", {"operations": kit.ops})
    out["ops"] = r.get("count")
    out["notes"] = [x.get("notes") for x in r.get("results", []) if x.get("notes")]
    args = {}
    if load_into: args["load_into"] = load_into
    if overwrite: args["overwrite"] = True
    out["save"] = c.ok("save_family", args)
    return out


VIEWS = {"frente_iso": [-0.7, -1, -0.55], "atras_iso": [0.8, 1, -0.6], "frente": [0, -1, -0.0001],
         "lado": [-1, 0, -0.0001], "planta": [0.0001, 0.0001, -1]}


def review(c, family_title, outdir, views=("frente_iso", "frente", "lado", "atras_iso"), style="shaded", px=1400):
    """Renderiza la familia desde varios angulos y devuelve las rutas PNG. SIEMPRE mirarlas antes de cargarla al
    proyecto y compararlas con la foto de referencia (silueta de frente, perfil de lado, proporciones)."""
    os.makedirs(outdir, exist_ok=True)
    paths = []
    for v in views:
        err, txt, _ = c.call("create_view_3d", {"document": family_title, "name": "Rev " + v, "direction": VIEWS[v], "style": style})
        if err:   # ya existe: buscarla
            err, txt2, _ = c.call("list_views", {"document": family_title})
            vid = next((x["id"] for x in json.loads(txt2) if x.get("name") == "Rev " + v), None)
        else:
            vid = json.loads(txt)["id"]
        p = os.path.join(outdir, "%s_%s.png" % (family_title, v))
        if os.path.exists(p): os.remove(p)
        c.call("export_view_image", {"document": family_title, "view_id": vid, "pixel_size": px, "margin_m": 0.05, "save_to": p})
        paths.append(p)
    return paths
