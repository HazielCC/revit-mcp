// RevitMcp: creacion de FAMILIAS (.rfa) con herramientas estructuradas: plantillas, extrusion, revolucion, caja parametrica,
// parametros, tipos y guardado/carga en un proyecto. No ejecuta codigo arbitrario.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private sealed class OverwriteFamilies : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = true; return true; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = true; return true; }
        }

        private static Document RequireFamilyDoc(Document doc)
        {
            if (!doc.IsFamilyDocument) throw new RpcException(409, "El documento activo no es una familia. Crea una con create_family (o pasa 'document' con el titulo de una familia abierta).");
            return doc;
        }

        private static object ListFamilyTemplates(UIApplication app, JsonElement p)
        {
            string root = app.Application.FamilyTemplatePath;
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) throw new RpcException(400, "Revit no tiene carpeta de plantillas de familia configurada.");
            string q = OptStr(p, "query");
            var all = Directory.EnumerateFiles(root, "*.rft", SearchOption.AllDirectories)
                .Where(f => q == null || Path.GetFileNameWithoutExtension(f).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(f => f).ToList();
            return new Dictionary<string, object>
            {
                ["root"] = root, ["total"] = all.Count,
                ["templates"] = all.Take(Limit(p)).Select(f => new Dictionary<string, object> { ["name"] = Path.GetFileNameWithoutExtension(f), ["path"] = f }).ToList(),
            };
        }

        private static object CreateFamily(UIApplication app, JsonElement p)
        {
            var path = RequirePath(p, "path", ".rfa");
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + path);
            var dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir)) throw new RpcException(400, "No existe la carpeta: " + dir);
            string tpl = GetString(p, "template").Trim();
            string tplPath;
            if (Path.IsPathRooted(tpl)) tplPath = RequirePath(p, "template", ".rft");
            else
            {
                string root = app.Application.FamilyTemplatePath;
                string want = Path.GetFileNameWithoutExtension(tpl);
                var hits = Directory.Exists(root) ? Directory.EnumerateFiles(root, "*.rft", SearchOption.AllDirectories)
                    .Where(f => string.Equals(Path.GetFileNameWithoutExtension(f), want, StringComparison.OrdinalIgnoreCase)).ToList() : new List<string>();
                if (hits.Count == 0) throw new RpcException(400, "No hay una plantilla llamada '" + want + "' (usa list_family_templates).");
                if (hits.Count > 1) throw new RpcException(400, "'" + want + "' coincide con varias plantillas; pasa la ruta completa.");
                tplPath = hits[0];
            }
            if (!File.Exists(tplPath)) throw new RpcException(400, "No existe la plantilla: " + tplPath);
            var fam = app.Application.NewFamilyDocument(tplPath);
            try { fam.SaveAs(path); }
            finally { try { fam.Close(false); } catch { } }
            var uidoc = app.OpenAndActivateDocument(path);
            var info = (Dictionary<string, object>)DocInfo(uidoc.Document);
            info["note"] = "Familia abierta y activa. Agrega geometria con add_family_box / add_family_extrusion / add_family_revolve, parametros y tipos, y termina con save_family.";
            return info;
        }

        // ------------------------------------------------------------------ geometria
        private static Material FamilyMaterial(Document fam, JsonElement p)
        {
            if (!p.TryGetProperty("material", out var m) || m.ValueKind == JsonValueKind.Null) return null;
            if (m.ValueKind != JsonValueKind.Object) throw new RpcException(400, "'material' debe ser {name, color:[r,g,b]}.");
            string name = GetString(m, "name").Trim();
            var existing = new FilteredElementCollector(fam).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null) return existing;
            if (!m.TryGetProperty("color", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() != 3) throw new RpcException(400, "material.color debe ser [r, g, b] (el material no existe en la familia).");
            var rgb = c.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetInt32() : -1).ToArray();
            if (rgb.Any(v => v < 0 || v > 255)) throw new RpcException(400, "material.color: enteros 0-255.");
            var mat = (Material)fam.GetElement(Material.Create(fam, name));
            mat.Color = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
            return mat;
        }

        private static List<XYZ> PolygonPoints(JsonElement p, string key, double z, int min, int max)
        {
            if (!p.TryGetProperty(key, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < min || a.GetArrayLength() > max)
                throw new RpcException(400, "'" + key + "' debe ser una lista de " + min + " a " + max + " puntos [x, y] en metros.");
            var pts = new List<XYZ>();
            foreach (var e in a.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2 || e[0].ValueKind != JsonValueKind.Number || e[1].ValueKind != JsonValueKind.Number)
                    throw new RpcException(400, "Cada punto de '" + key + "' es [x, y].");
                double x = e[0].GetDouble(), y = e[1].GetDouble();
                if (Math.Abs(x) > 1000 || Math.Abs(y) > 1000) throw new RpcException(400, "Punto fuera de rango (max 1000 m).");
                pts.Add(new XYZ(x / FtToM, y / FtToM, z));
            }
            return pts;
        }

        private static CurveArrArray LoopFrom(List<XYZ> pts)
        {
            var ca = new CurveArray();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                if (a.DistanceTo(b) < 0.005) throw new RpcException(400, "Dos puntos consecutivos del perfil coinciden o estan a menos de 1.5 mm.");
                ca.Append(Line.CreateBound(a, b));
            }
            var arr = new CurveArrArray(); arr.Append(ca); return arr;
        }

        private static CurveArrArray ProfileFrom(JsonElement p, double z) => ProfileFrom(p, (u, v) => new XYZ(u, v, z));

        /// <summary>Perfil cerrado en coordenadas 2D (u, v) que 'map' lleva al plano de dibujo (planta, frente o lateral).
        /// 'fillet_m' redondea TODAS las esquinas de rectangle/polygon con arcos tangentes reales (no facetas).</summary>
        private static CurveArrArray ProfileFrom(JsonElement p, Func<double, double, XYZ> map)
        {
            if (!p.TryGetProperty("profile", out var pr) || pr.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Falta 'profile' {shape: rectangle|circle|polygon, ...}.");
            var arr = new CurveArrArray();
            arr.Append(ProfileCurves(pr, map, out _));
            return arr;
        }

        internal static CurveArray ProfileCurves(JsonElement pr, Func<double, double, XYZ> map, out string shape)
        {
            shape = (OptStr(pr, "shape") ?? "").ToLowerInvariant();
            double cx = 0, cy = 0;
            if (pr.TryGetProperty("center", out _)) { var c = GetPoint(pr, "center", 0); cx = c.X; cy = c.Y; }
            double fillet = OptNum(pr, "fillet_m", 0) / FtToM;
            if (fillet < 0 || fillet > 50 / FtToM) throw new RpcException(400, "fillet_m: 0 a 50.");
            if (shape == "rectangle")
            {
                double w = OptNum(pr, "width_m", 0) / FtToM / 2, d = OptNum(pr, "depth_m", 0) / FtToM / 2;
                if (w < 0.0015 / FtToM || d < 0.0015 / FtToM || w > 500 / FtToM || d > 500 / FtToM) throw new RpcException(400, "rectangle: width_m y depth_m entre 0.003 y 1000.");
                return FilletLoop(new List<XYZ> { new XYZ(cx - w, cy - d, 0), new XYZ(cx + w, cy - d, 0), new XYZ(cx + w, cy + d, 0), new XYZ(cx - w, cy + d, 0) }, fillet, map);
            }
            if (shape == "circle")
            {
                double r = OptNum(pr, "radius_m", 0) / FtToM;
                if (r < 0.0015 / FtToM || r > 500 / FtToM) throw new RpcException(400, "circle: radius_m entre 0.0015 y 500.");
                var ca = new CurveArray();   // dos semicirculos (asi los acepta tambien NewBlend)
                ca.Append(Arc.Create(map(cx + r, cy), map(cx - r, cy), map(cx, cy + r)));
                ca.Append(Arc.Create(map(cx - r, cy), map(cx + r, cy), map(cx, cy - r)));
                return ca;
            }
            if (shape == "polygon")
            {
                var pts = PolygonPoints(pr, "points", 0, 3, 200);
                return FilletLoop(pts.Select(q => new XYZ(q.X + cx, q.Y + cy, 0)).ToList(), fillet, map);
            }
            throw new RpcException(400, "profile.shape: rectangle, circle o polygon.");
        }

        /// <summary>Lazo cerrado de lineas con las esquinas redondeadas por arcos tangentes de radio r (pies).
        /// Si el radio no cabe en una esquina se reduce lo justo (mitad del tramo mas corto). r = 0: poligono normal.</summary>
        internal static CurveArray FilletLoop(List<XYZ> uv, double r, Func<double, double, XYZ> map)
        {
            const double minLen = 0.005;   // ~1.5 mm, por encima de la tolerancia de curva corta de Revit
            int n = uv.Count;
            for (int i = 0; i < n; i++)
                if (uv[i].DistanceTo(uv[(i + 1) % n]) < minLen) throw new RpcException(400, "Dos puntos consecutivos del perfil coinciden o estan a menos de 1.5 mm.");
            var ca = new CurveArray();
            if (r <= 0)
            {
                for (int i = 0; i < n; i++) ca.Append(Line.CreateBound(map(uv[i].X, uv[i].Y), map(uv[(i + 1) % n].X, uv[(i + 1) % n].Y)));
                return ca;
            }
            var a = new XYZ[n]; var b = new XYZ[n]; var mid = new XYZ[n];
            for (int i = 0; i < n; i++)
            {
                XYZ p0 = uv[(i + n - 1) % n], p1 = uv[i], p2 = uv[(i + 1) % n];
                var u1 = (p0 - p1).Normalize(); var u2 = (p2 - p1).Normalize();
                double th = Math.Acos(Math.Max(-1, Math.Min(1, u1.DotProduct(u2))));
                if (th < 1e-3 || th > Math.PI - 1e-3) { a[i] = b[i] = p1; continue; }   // recta o pico: sin arco
                double t = r / Math.Tan(th / 2);
                double tmax = Math.Min(p0.DistanceTo(p1), p2.DistanceTo(p1)) * 0.5;
                if (t > tmax) t = tmax;
                double rr = t * Math.Tan(th / 2);
                // En esquinas casi rectas (curvas hechas con muchos puntos) el arco sale diminuto: Revit lo rechaza
                // (ShortCurveTolerance). Ahi no se redondea; la curva ya la dan los puntos.
                if (rr < minLen || rr * (Math.PI - th) < minLen || t < minLen) { a[i] = b[i] = p1; continue; }
                a[i] = p1 + u1 * t; b[i] = p1 + u2 * t;
                var bis = (u1 + u2).Normalize();
                var center = p1 + bis * (rr / Math.Sin(th / 2));
                mid[i] = center - bis * rr;
            }
            for (int i = 0; i < n; i++)
            {
                if (mid[i] != null) ca.Append(Arc.Create(map(a[i].X, a[i].Y), map(b[i].X, b[i].Y), map(mid[i].X, mid[i].Y)));
                var nx = a[(i + 1) % n];
                if (b[i].DistanceTo(nx) >= minLen) ca.Append(Line.CreateBound(map(b[i].X, b[i].Y), map(nx.X, nx.Y)));
            }
            return ca;
        }

        private static void ApplyFormMaterial(Document fam, GenericForm form, Material mat)
        {
            if (mat == null) return;
            var mp = form.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
            if (mp != null && !mp.IsReadOnly) mp.Set(mat.Id);
        }

        private static object FormResult(GenericForm f, string kind, bool solid)
        {
            var bb = f.get_BoundingBox(null);
            return new Dictionary<string, object>
            {
                ["id"] = f.Id.Value, ["kind"] = kind, ["solid"] = solid,
                ["size_m"] = bb == null ? null : new[] { Math.Round((bb.Max.X - bb.Min.X) * FtToM, 3), Math.Round((bb.Max.Y - bb.Min.Y) * FtToM, 3), Math.Round((bb.Max.Z - bb.Min.Z) * FtToM, 3) },
            };
        }

        // Un vacio creado por la API (NewExtrusion/NewRevolution/... con isSolid=false) NO corta nada por si solo: la UI del
        // editor de familias hace el corte automaticamente, la API no. En familias normales el corte es una GeomCombination
        // (Document.CombineElements con el vacio y los solidos); SolidSolidCutUtils solo vale en familias conceptuales,
        // adaptativas o de muro cortina por patron. Corta cada forma solida cuya caja envolvente toca la del vacio.
        // Devuelve los ids cortados y anota en 'notes' lo que Revit rechace (antes fallaba en silencio: el hueco no aparecia).
        // La GeomCombination se dibuja con SU material (por defecto el de la categoria), no con el de la forma que contiene:
        // sin esto la pieza cortada cambia de color. Copia el material y, si estaba amarrado a un parametro, la asociacion.
        private static void CopyFormMaterial(Document fam, Element from, Element to, List<string> notes)
        {
            try
            {
                var src = from.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                var dst = to?.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                if (src == null || dst == null || dst.IsReadOnly) { notes?.Add("no se pudo copiar el material a la combinacion " + to?.Id.Value); return; }
                var fm = fam.FamilyManager;
                var assoc = fm.GetAssociatedFamilyParameter(src);
                if (assoc != null) fm.AssociateElementParameterToFamilyParameter(dst, assoc);
                else dst.Set(src.AsElementId());
            }
            catch (Exception ex) { notes?.Add("material de la combinacion: " + ex.Message); }
        }

        private static double SolidVolume(Element e)
        {
            double v = 0;
            if (e == null) return 0;
            var ge = e.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Fine });
            if (ge == null) return 0;
            foreach (var o in ge)
            {
                if (o is Solid s) v += s.Volume;
                else if (o is GeometryInstance gi) foreach (var o2 in gi.GetInstanceGeometry()) if (o2 is Solid s2) v += s2.Volume;
            }
            return v;
        }

        private static List<long> CutSolidsWithVoid(Document fam, GenericForm voidForm, List<string> notes)
        {
            var cut = new List<long>();
            if (voidForm == null || voidForm.IsSolid) return cut;
            fam.Regenerate();
            var vb = voidForm.get_BoundingBox(null);
            if (vb == null) return cut;
            const double tol = 1e-6;
            var targets = new List<GenericForm>();
            foreach (var f in new FilteredElementCollector(fam).OfClass(typeof(GenericForm)).Cast<GenericForm>())
            {
                if (f.Id == voidForm.Id || !f.IsSolid) continue;
                var sb = f.get_BoundingBox(null);
                if (sb == null) continue;
                bool overlap = sb.Min.X < vb.Max.X - tol && sb.Max.X > vb.Min.X + tol
                            && sb.Min.Y < vb.Max.Y - tol && sb.Max.Y > vb.Min.Y + tol
                            && sb.Min.Z < vb.Max.Z - tol && sb.Max.Z > vb.Min.Z + tol;
                if (overlap) targets.Add(f);
            }
            if (targets.Count == 0) { notes?.Add("el vacio no toca ninguna forma solida: no corta nada"); return cut; }

            if (SolidSolidCutUtils.IsElementFromAppropriateContext(voidForm))
            {
                foreach (var f in targets)
                {
                    try
                    {
                        if (SolidSolidCutUtils.CanElementCutElement(voidForm, f, out var why)) { SolidSolidCutUtils.AddCutBetweenSolids(fam, f, voidForm); cut.Add(f.Id.Value); }
                        else if (why != CutFailureReason.CutAlreadyExists) notes?.Add("el vacio no puede cortar la forma " + f.Id.Value + " (" + why + ")");
                    }
                    catch (Exception ex) { notes?.Add("corte fallido con " + f.Id.Value + ": " + ex.Message); }
                }
            }
            else
            {
                // Una GeomCombination INDEPENDIENTE por solido: [solido, vacio]. No se fusionan combinaciones existentes:
                // hacerlo une los solidos entre si y todos toman un solo material.
                foreach (var f in targets)
                {
                    try
                    {
                        double before = SolidVolume(f);
                        var arr = new CombinableElementArray();
                        arr.Append(f);
                        arr.Append(voidForm);
                        var comb = fam.CombineElements(arr);
                        CopyFormMaterial(fam, f, comb, notes);
                        fam.Regenerate();
                        double after = SolidVolume(comb);
                        if (after > 0 && after < before - 1e-6) cut.Add(f.Id.Value);
                        else notes?.Add("la forma " + f.Id.Value + " se combino con el vacio pero su volumen no bajo (" + Math.Round(before * Math.Pow(FtToM, 3), 5) + " -> " + Math.Round(after * Math.Pow(FtToM, 3), 5) + " m3)");
                    }
                    catch (Exception ex) { notes?.Add("corte fallido con " + f.Id.Value + ": " + ex.GetType().Name + ": " + ex.Message); }
                }
            }
            fam.Regenerate();
            return cut;
        }

        private static object AddFamilyExtrusion(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            double h = OptNum(p, "height_m", 1) / FtToM, baseZ = OptNum(p, "base_m", 0) / FtToM;
            if (h <= 0.003 / FtToM || h > 500 / FtToM) throw new RpcException(400, "height_m entre 0.003 y 1000.");
            if (Math.Abs(baseZ) > 500 / FtToM) throw new RpcException(400, "base_m fuera de rango.");
            bool solid = !(p.TryGetProperty("solid", out var sv) && sv.ValueKind == JsonValueKind.False);
            // plane: plan = perfil [x, y] extruido hacia arriba desde base_m (cota z); front = perfil [x, z] (alzado frontal)
            // extruido hacia +y desde base_m (cota y); side = perfil [y, z] (alzado lateral) extruido hacia +x desde base_m (cota x).
            string plane = (OptStr(p, "plane") ?? "plan").ToLowerInvariant();
            Func<double, double, XYZ> map; XYZ normal, origin;
            if (plane == "plan") { map = (u, v) => new XYZ(u, v, baseZ); normal = XYZ.BasisZ; origin = new XYZ(0, 0, baseZ); }
            else if (plane == "front") { map = (u, v) => new XYZ(u, baseZ, v); normal = XYZ.BasisY; origin = new XYZ(0, baseZ, 0); }
            else if (plane == "side") { map = (u, v) => new XYZ(baseZ, u, v); normal = XYZ.BasisX; origin = new XYZ(baseZ, 0, 0); }
            else throw new RpcException(400, "plane: plan (def.), front o side.");
            var profile = ProfileFrom(p, map);
            return InTransaction(fam, "Claude MCP: add_family_extrusion", () =>
            {
                var mat = FamilyMaterial(fam, p);
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(normal, origin));
                var ext = fam.FamilyCreate.NewExtrusion(solid, profile, sp, h);
                if (solid) ApplyFormMaterial(fam, ext, mat);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(ext, "extrusion", solid);
                if (!solid) { var notes = new List<string>(); res["cuts"] = CutSolidsWithVoid(fam, ext, notes); if (notes.Count > 0) res["notes"] = notes; }
                return res;
            });
        }

        private static object AddFamilyRevolve(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            var pts = PolygonPoints(p, "points", 0, 3, 200);   // [radio, altura] en metros
            if (pts.Any(q => q.X < -1e-9)) throw new RpcException(400, "En 'points' = [radio, altura] el radio no puede ser negativo (el perfil va a un lado del eje).");
            double ang = OptNum(p, "angle_deg", 360);
            if (ang <= 0 || ang > 360) throw new RpcException(400, "angle_deg: 0 a 360.");
            bool solid = !(p.TryGetProperty("solid", out var sv) && sv.ValueKind == JsonValueKind.False);
            var prof3 = pts.Select(q => new XYZ(q.X, 0, q.Y)).ToList();   // plano XZ: x = radio, z = altura
            var profile = LoopFrom(prof3);
            return InTransaction(fam, "Claude MCP: add_family_revolve", () =>
            {
                var mat = FamilyMaterial(fam, p);
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisY, XYZ.Zero));
                var axis = Line.CreateBound(XYZ.Zero, new XYZ(0, 0, 1));
                var rev = fam.FamilyCreate.NewRevolution(solid, profile, sp, axis, 0, ang * Math.PI / 180.0);
                if (solid) ApplyFormMaterial(fam, rev, mat);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(rev, "revolution", solid);
                if (!solid) { var notes = new List<string>(); res["cuts"] = CutSolidsWithVoid(fam, rev, notes); if (notes.Count > 0) res["notes"] = notes; }
                return res;
            });
        }

        // ------------------------------------------------------------------ parametros y tipos
        private static ForgeTypeId SpecOf(string t)
        {
            switch ((t ?? "length").ToLowerInvariant())
            {
                case "length": return SpecTypeId.Length;
                case "angle": return SpecTypeId.Angle;
                case "number": return SpecTypeId.Number;
                case "integer": return SpecTypeId.Int.Integer;
                case "text": return SpecTypeId.String.Text;
                case "yesno": return SpecTypeId.Boolean.YesNo;
                case "material": return SpecTypeId.Reference.Material;
                default: throw new RpcException(400, "type: length, angle, number, integer, text, yesno o material.");
            }
        }

        private static void SetFamilyParamValue(Document fam, FamilyParameter fp, JsonElement v)
        {
            var fm = fam.FamilyManager;
            if (fp.IsDeterminedByFormula || !string.IsNullOrEmpty(fp.Formula)) throw new RpcException(400, "El parametro '" + fp.Definition.Name + "' lo calcula una formula (" + fp.Formula + "): no se le puede dar un valor; cambia los parametros de los que depende o quitale la formula con set_family_formula.");
            var spec = fp.Definition.GetDataType();
            if (spec == SpecTypeId.Length) { if (v.ValueKind != JsonValueKind.Number) throw new RpcException(400, "'" + fp.Definition.Name + "' es longitud: valor numerico en metros."); fm.Set(fp, v.GetDouble() / FtToM); }
            else if (spec == SpecTypeId.Angle) { if (v.ValueKind != JsonValueKind.Number) throw new RpcException(400, "'" + fp.Definition.Name + "' es angulo: valor en grados."); fm.Set(fp, v.GetDouble() * Math.PI / 180.0); }
            else if (spec == SpecTypeId.Number) { if (v.ValueKind != JsonValueKind.Number) throw new RpcException(400, "'" + fp.Definition.Name + "' es numero."); fm.Set(fp, v.GetDouble()); }
            else if (spec == SpecTypeId.Int.Integer) { if (v.ValueKind != JsonValueKind.Number) throw new RpcException(400, "'" + fp.Definition.Name + "' es entero."); fm.Set(fp, v.GetInt32()); }
            else if (spec == SpecTypeId.String.Text) { if (v.ValueKind != JsonValueKind.String) throw new RpcException(400, "'" + fp.Definition.Name + "' es texto."); fm.Set(fp, v.GetString()); }
            else if (spec == SpecTypeId.Boolean.YesNo) { if (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False) throw new RpcException(400, "'" + fp.Definition.Name + "' es si/no (true/false)."); fm.Set(fp, v.ValueKind == JsonValueKind.True ? 1 : 0); }
            else if (spec == SpecTypeId.Reference.Material)
            {
                if (v.ValueKind != JsonValueKind.String) throw new RpcException(400, "'" + fp.Definition.Name + "' es material: nombre de un material de la familia.");
                var mat = new FilteredElementCollector(fam).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => string.Equals(x.Name, v.GetString(), StringComparison.OrdinalIgnoreCase))
                    ?? throw new RpcException(400, "La familia no tiene el material '" + v.GetString() + "' (crealo con 'material' en add_family_box/extrusion).");
                fm.Set(fp, mat.Id);
            }
            else throw new RpcException(400, "Tipo de parametro no soportado para asignar valor.");
        }

        private static void EnsureCurrentType(Document fam, string name)
        {
            var fm = fam.FamilyManager;
            if (fm.CurrentType == null) fm.NewType(name);
        }

        private static ForgeTypeId GroupOf(string g)
        {
            switch ((g ?? "geometry").ToLowerInvariant())
            {
                case "geometry": return GroupTypeId.Geometry;
                case "materials": return GroupTypeId.Materials;
                case "data": return GroupTypeId.Data;
                case "identity": return GroupTypeId.IdentityData;
                default: throw new RpcException(400, "group: geometry, materials, data o identity.");
            }
        }

        private static object AddFamilyParameter(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            string name = GetString(p, "name").Trim();
            if (name.Length > 60 || name.IndexOfAny(new[] { '\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~' }) >= 0) throw new RpcException(400, "name invalido (1-60 caracteres, sin \\ : { } [ ] | ; < > ? ` ~).");
            var fm = fam.FamilyManager;
            if (fm.get_Parameter(name) != null) throw new RpcException(400, "Ya existe un parametro '" + name + "'.");
            var spec = SpecOf(OptStr(p, "type")); var group = GroupOf(OptStr(p, "group") ?? (OptStr(p, "type") == "material" ? "materials" : "geometry"));
            bool inst = p.TryGetProperty("instance", out var iv) && iv.ValueKind == JsonValueKind.True;
            return InTransaction(fam, "Claude MCP: add_family_parameter", () =>
            {
                EnsureCurrentType(fam, Path.GetFileNameWithoutExtension(fam.Title));
                var fp = fm.AddParameter(name, group, spec, inst);
                string formula = OptStr(p, "formula");
                if (!string.IsNullOrWhiteSpace(formula))
                {
                    if (p.TryGetProperty("value", out var vv) && vv.ValueKind != JsonValueKind.Null) throw new RpcException(400, "Pasa 'value' o 'formula', no ambos.");
                    SetFormulaChecked(fam, fp, formula);
                    fam.Regenerate();
                }
                else if (p.TryGetProperty("value", out var v) && v.ValueKind != JsonValueKind.Null) SetFamilyParamValue(fam, fp, v);
                return new Dictionary<string, object> { ["name"] = name, ["type"] = OptStr(p, "type") ?? "length", ["instance"] = inst, ["formula"] = fp.Formula, ["value"] = ParamDisplay(fam, fp) };
            });
        }

        private static object AddFamilyType(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            string name = GetString(p, "name").Trim();
            if (name.Length > 60) throw new RpcException(400, "name: maximo 60 caracteres.");
            var fm = fam.FamilyManager;
            bool rename = p.TryGetProperty("rename_current", out var rc) && rc.ValueKind == JsonValueKind.True;
            // rename_current con el nombre que YA tiene el tipo actual = solo aplicar 'values' (antes fallaba con "Ya existe").
            bool sameAsCurrent = rename && fm.CurrentType != null && string.Equals(fm.CurrentType.Name, name, StringComparison.OrdinalIgnoreCase);
            if (!sameAsCurrent && fm.Types.Cast<FamilyType>().Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))) throw new RpcException(400, "Ya existe el tipo '" + name + "'.");
            return InTransaction(fam, "Claude MCP: add_family_type", () =>
            {
                FamilyType ft;
                if (sameAsCurrent) ft = fm.CurrentType;
                else if (rename && fm.CurrentType != null) { fm.RenameCurrentType(name); ft = fm.CurrentType; }   // la plantilla trae un tipo sin nombre: se aprovecha en vez de dejarlo vacio
                // Algunas plantillas (p. ej. Mobiliario metrico) no traen ningun tipo: rename_current crea el primero
                // en vez de fallar con "There is no current type".
                else { ft = fm.NewType(name); fm.CurrentType = ft; }
                var set = new List<string>();
                if (p.TryGetProperty("values", out var vals) && vals.ValueKind == JsonValueKind.Object)
                    foreach (var kv in vals.EnumerateObject())
                    {
                        var fp = fm.get_Parameter(kv.Name) ?? throw new RpcException(400, "No existe el parametro '" + kv.Name + "' (add_family_parameter / get_family_info).");
                        SetFamilyParamValue(fam, fp, kv.Value); set.Add(kv.Name);
                    }
                fam.Regenerate();
                return new Dictionary<string, object> { ["type"] = name, ["values_set"] = set, ["types_total"] = fm.Types.Size };
            });
        }

        // ------------------------------------------------------------------ caja parametrica
        private static ReferencePlane CenterPlane(Document fam, XYZ dir)
        {
            return new FilteredElementCollector(fam).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>()
                .FirstOrDefault(r => Math.Abs(r.Normal.DotProduct(dir)) > 0.99 && Math.Abs(r.GetPlane().Origin.DotProduct(dir)) < 1e-6);
        }

        private static object AddFamilyBox(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            double w = OptNum(p, "width_m", 1), d = OptNum(p, "depth_m", 1), h = OptNum(p, "height_m", 1);
            if (w < 0.01 || d < 0.01 || h < 0.01 || w > 200 || d > 200 || h > 200) throw new RpcException(400, "width_m, depth_m y height_m: 0.01 a 200.");
            string nW = OptStr(p, "width_param") ?? "Ancho", nD = OptStr(p, "depth_param") ?? "Fondo", nH = OptStr(p, "height_param") ?? "Altura";
            var fm = fam.FamilyManager;
            foreach (var n in new[] { nW, nD, nH }) if (fm.get_Parameter(n) != null) throw new RpcException(400, "Ya existe un parametro '" + n + "'; usa otros nombres (width_param, depth_param, height_param).");
            if (new[] { nW, nD, nH }.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 3) throw new RpcException(400, "Los 3 nombres de parametro deben ser distintos.");
            var plan = new FilteredElementCollector(fam).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
                ?? throw new RpcException(400, "La plantilla de familia no tiene vista de planta; usa una plantilla de modelo generico.");
            double wf = w / FtToM, df = d / FtToM, hf = h / FtToM;
            return InTransaction(fam, "Claude MCP: add_family_box", () =>
            {
                var mat = FamilyMaterial(fam, p);
                EnsureCurrentType(fam, Path.GetFileNameWithoutExtension(fam.Title));
                var pW = fm.AddParameter(nW, GroupTypeId.Geometry, SpecTypeId.Length, false);
                var pD = fm.AddParameter(nD, GroupTypeId.Geometry, SpecTypeId.Length, false);
                var pH = fm.AddParameter(nH, GroupTypeId.Geometry, SpecTypeId.Length, false);
                FamilyParameter pM = null;
                if (mat != null) pM = fm.AddParameter("Material", GroupTypeId.Materials, SpecTypeId.Reference.Material, false);

                string tag = "MCP " + Guid.NewGuid().ToString("N").Substring(0, 4);
                var cf = fam.FamilyCreate;
                var rpL = cf.NewReferencePlane(new XYZ(-wf / 2, -df / 2 - 2, 0), new XYZ(-wf / 2, df / 2 + 2, 0), XYZ.BasisZ, plan); rpL.Name = tag + " izq";
                var rpR = cf.NewReferencePlane(new XYZ(wf / 2, -df / 2 - 2, 0), new XYZ(wf / 2, df / 2 + 2, 0), XYZ.BasisZ, plan); rpR.Name = tag + " der";
                var rpF = cf.NewReferencePlane(new XYZ(-wf / 2 - 2, -df / 2, 0), new XYZ(wf / 2 + 2, -df / 2, 0), XYZ.BasisZ, plan); rpF.Name = tag + " frente";
                var rpB = cf.NewReferencePlane(new XYZ(-wf / 2 - 2, df / 2, 0), new XYZ(wf / 2 + 2, df / 2, 0), XYZ.BasisZ, plan); rpB.Name = tag + " fondo";
                fam.Regenerate();

                var notes = new List<string>();
                ReferenceArray Refs(params ReferencePlane[] rps) { var ra = new ReferenceArray(); foreach (var r in rps) ra.Append(r.GetReference()); return ra; }
                var dW = cf.NewDimension(plan, Line.CreateBound(new XYZ(-wf / 2, -df / 2 - 1, 0), new XYZ(wf / 2, -df / 2 - 1, 0)), Refs(rpL, rpR)); dW.FamilyLabel = pW;
                var dD = cf.NewDimension(plan, Line.CreateBound(new XYZ(wf / 2 + 1, -df / 2, 0), new XYZ(wf / 2 + 1, df / 2, 0)), Refs(rpF, rpB)); dD.FamilyLabel = pD;
                try   // simetria respecto a los planos centrales de la plantilla
                {
                    var cLR = CenterPlane(fam, XYZ.BasisX); var cFB = CenterPlane(fam, XYZ.BasisY);
                    if (cLR != null) { var eq = cf.NewDimension(plan, Line.CreateBound(new XYZ(-wf / 2, -df / 2 - 1.8, 0), new XYZ(wf / 2, -df / 2 - 1.8, 0)), Refs(rpL, cLR, rpR)); eq.AreSegmentsEqual = true; }
                    if (cFB != null) { var eq = cf.NewDimension(plan, Line.CreateBound(new XYZ(wf / 2 + 1.8, -df / 2, 0), new XYZ(wf / 2 + 1.8, df / 2, 0)), Refs(rpF, cFB, rpB)); eq.AreSegmentsEqual = true; }
                    if (cLR == null || cFB == null) notes.Add("La plantilla no tiene planos centrales: la caja crece hacia un solo lado al cambiar de tamano.");
                }
                catch (Exception ex) { notes.Add("No se pudo centrar la caja (" + ex.GetType().Name + "): al cambiar el ancho/fondo se movera un lado."); }

                var loop = LoopFrom(new List<XYZ> { new XYZ(-wf / 2, -df / 2, 0), new XYZ(wf / 2, -df / 2, 0), new XYZ(wf / 2, df / 2, 0), new XYZ(-wf / 2, df / 2, 0) });
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                var ext = cf.NewExtrusion(true, loop, sp, hf);
                fam.Regenerate();
                int aligned = 0;
                foreach (var id in ext.Sketch.GetAllElements())
                {
                    var mc = fam.GetElement(id) as ModelCurve; var ln = mc?.GeometryCurve as Line; if (ln == null) continue;
                    var mid = (ln.GetEndPoint(0) + ln.GetEndPoint(1)) / 2; var dir = ln.Direction;
                    ReferencePlane target = Math.Abs(dir.Y) > 0.99 ? (mid.X < 0 ? rpL : rpR) : (mid.Y < 0 ? rpF : rpB);
                    try { cf.NewAlignment(plan, target.GetReference(), ln.Reference); aligned++; } catch (Exception ex) { notes.Add("alineacion fallida: " + ex.GetType().Name); }
                }
                var endP = ext.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM);
                if (endP != null) fm.AssociateElementParameterToFamilyParameter(endP, pH);
                if (mat != null) { var mp = ext.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM); if (mp != null) fm.AssociateElementParameterToFamilyParameter(mp, pM); fm.Set(pM, mat.Id); }
                fm.Set(pW, wf); fm.Set(pD, df); fm.Set(pH, hf);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(ext, "parametric_box", true);
                res["parameters"] = new[] { nW, nD, nH }; res["aligned_edges"] = aligned; res["notes"] = notes;
                return res;
            });
        }

        // ------------------------------------------------------------------ consulta y guardado
        private static object GetFamilyInfo(Document fam)
        {
            RequireFamilyDoc(fam);
            var fm = fam.FamilyManager; var cur = fm.CurrentType;
            object ValueOf(FamilyParameter fp)
            {
                try
                {
                    if (cur == null) return null;
                    var spec = fp.Definition.GetDataType();
                    if (spec == SpecTypeId.Length) return Math.Round((cur.AsDouble(fp) ?? 0) * FtToM, 4);
                    if (spec == SpecTypeId.Angle) return Math.Round((cur.AsDouble(fp) ?? 0) * 180 / Math.PI, 3);
                    if (spec == SpecTypeId.String.Text) return cur.AsString(fp);
                    if (spec == SpecTypeId.Reference.Material) { var id = cur.AsElementId(fp); return id == null || id == ElementId.InvalidElementId ? null : fam.GetElement(id)?.Name; }
                    if (spec == SpecTypeId.Int.Integer || spec == SpecTypeId.Boolean.YesNo) return cur.AsInteger(fp);
                    return cur.AsDouble(fp);
                }
                catch { return null; }
            }
            var prms = fm.Parameters.Cast<FamilyParameter>().Where(x => !x.Definition.Name.StartsWith("<", StringComparison.Ordinal)).OrderBy(x => x.Definition.Name)
                .Select(x => new Dictionary<string, object> { ["name"] = x.Definition.Name, ["instance"] = x.IsInstance, ["read_only"] = x.IsReadOnly, ["formula"] = x.Formula, ["value"] = ValueOf(x) }).Take(200).ToList();
            var forms = new FilteredElementCollector(fam).OfClass(typeof(GenericForm)).Cast<GenericForm>().Select(f => { var bb = f.get_BoundingBox(null); return new Dictionary<string, object> { ["id"] = f.Id.Value, ["type"] = f.GetType().Name, ["solid"] = f.IsSolid,
                    ["size_m"] = bb == null ? null : new[] { Math.Round((bb.Max.X - bb.Min.X) * FtToM, 3), Math.Round((bb.Max.Y - bb.Min.Y) * FtToM, 3), Math.Round((bb.Max.Z - bb.Min.Z) * FtToM, 3) },
                    ["center_m"] = bb == null ? null : new[] { Math.Round((bb.Max.X + bb.Min.X) / 2 * FtToM, 3), Math.Round((bb.Max.Y + bb.Min.Y) / 2 * FtToM, 3), Math.Round((bb.Max.Z + bb.Min.Z) / 2 * FtToM, 3) } }; }).ToList();
            XYZ omin = null, omax = null;
            foreach (var f in new FilteredElementCollector(fam).OfClass(typeof(GenericForm)).Cast<GenericForm>().Where(x => x.IsSolid))
            {
                var bb = f.get_BoundingBox(null); if (bb == null) continue;
                omin = omin == null ? bb.Min : new XYZ(Math.Min(omin.X, bb.Min.X), Math.Min(omin.Y, bb.Min.Y), Math.Min(omin.Z, bb.Min.Z));
                omax = omax == null ? bb.Max : new XYZ(Math.Max(omax.X, bb.Max.X), Math.Max(omax.Y, bb.Max.Y), Math.Max(omax.Z, bb.Max.Z));
            }
            return new Dictionary<string, object>
            {
                ["title"] = fam.Title, ["path"] = fam.PathName, ["category"] = fam.OwnerFamily?.FamilyCategory?.Name,
                ["overall_size_m"] = omin == null ? null : new[] { Math.Round((omax.X - omin.X) * FtToM, 3), Math.Round((omax.Y - omin.Y) * FtToM, 3), Math.Round((omax.Z - omin.Z) * FtToM, 3) },
                ["current_type"] = cur?.Name, ["types"] = fm.Types.Cast<FamilyType>().Select(t => t.Name).ToList(), ["parameters"] = prms, ["forms"] = forms,
                ["reference_planes"] = new FilteredElementCollector(fam).OfClass(typeof(ReferencePlane)).GetElementCount(),
            };
        }

        private static object SaveFamily(UIApplication app, Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            if (string.IsNullOrEmpty(fam.PathName)) throw new RpcException(400, "La familia no tiene archivo (usa create_family).");
            Document target = null;
            string into = OptStr(p, "load_into");
            if (into != null)
            {
                foreach (Document d in app.Application.Documents)
                    if (!d.IsLinked && !d.IsFamilyDocument && (string.Equals(d.Title, into, StringComparison.OrdinalIgnoreCase) || (d.PathName.Length > 0 && string.Equals(d.PathName, into, StringComparison.OrdinalIgnoreCase)))) { target = d; break; }
                if (target == null) throw new RpcException(400, "No hay un proyecto abierto '" + into + "' (get_context).");
                RequireBackup(target);
            }
            fam.Save();
            var res = new Dictionary<string, object> { ["saved"] = true, ["path"] = fam.PathName, ["size_kb"] = (int)(new FileInfo(fam.PathName).Length / 1024) };
            if (target != null)
            {
                bool overwrite = p.TryGetProperty("overwrite", out var ov) && ov.ValueKind == JsonValueKind.True;
                string famName = Path.GetFileNameWithoutExtension(fam.PathName);
                bool existed = new FilteredElementCollector(target).OfClass(typeof(Family)).Cast<Family>().Any(f => string.Equals(f.Name, famName, StringComparison.OrdinalIgnoreCase));
                Family loaded = fam.LoadFamily(target, overwrite ? (IFamilyLoadOptions)new OverwriteFamilies() : new KeepExistingFamilies());
                if (loaded == null) loaded = new FilteredElementCollector(target).OfClass(typeof(Family)).Cast<Family>().FirstOrDefault(f => string.Equals(f.Name, famName, StringComparison.OrdinalIgnoreCase));
                res["loaded_into"] = target.Title; res["family"] = loaded?.Name; res["already_loaded"] = existed;
                if (existed && !overwrite) res["note"] = "El proyecto ya tenia una familia con ese nombre y se conservo; usa overwrite=true para actualizarla.";
                if (loaded != null) res["types"] = loaded.GetFamilySymbolIds().Select(i => target.GetElement(i)?.Name).ToList();
            }
            return res;
        }
    }
}
