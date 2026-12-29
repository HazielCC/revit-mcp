// RevitMcp: familias parametricas avanzadas: formulas entre parametros, bloques (cajas/cilindros) con tamano, posicion y cota
// gobernados por parametros, barridos, fusiones y cambio de tipo actual.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitMcp
{
    internal static partial class Tools
    {
        // ------------------------------------------------------------------ formulas
        private static readonly HashSet<string> FormulaWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "sin", "cos", "tan", "asin", "acos", "atan", "sqrt", "abs", "exp", "log", "ln", "pi", "round", "roundup", "rounddown", "if", "and", "or", "not", "mm", "cm", "m", "ft", "in", "deg", "e" };

        private static List<string> FormulaRefs(Document fam, string formula, out string unknown)
        {
            unknown = null;
            var refs = new List<string>();
            string work = formula;
            foreach (var fp in fam.FamilyManager.Parameters.Cast<FamilyParameter>().OrderByDescending(x => x.Definition.Name.Length))
            {
                string n = fp.Definition.Name;
                var rx = new Regex(@"(?<![\p{L}\p{N}_])" + Regex.Escape(n) + @"(?![\p{L}\p{N}_])");
                if (rx.IsMatch(work)) { refs.Add(n); work = rx.Replace(work, " # "); }
            }
            foreach (Match m in Regex.Matches(work, @"[\p{L}_][\p{L}\p{N}_]*"))
                if (!FormulaWords.Contains(m.Value)) { unknown = m.Value; break; }
            return refs;
        }

        private static bool DependsOn(Document fam, string from, string target, HashSet<string> seen)
        {
            if (string.Equals(from, target, StringComparison.OrdinalIgnoreCase)) return true;
            if (!seen.Add(from)) return false;
            var fp = fam.FamilyManager.get_Parameter(from);
            if (fp == null || string.IsNullOrEmpty(fp.Formula)) return false;
            string unk;
            foreach (var r in FormulaRefs(fam, fp.Formula, out unk)) if (DependsOn(fam, r, target, seen)) return true;
            return false;
        }

        private static void SetFormulaChecked(Document fam, FamilyParameter fp, string formula)
        {
            string name = fp.Definition.Name;
            if (string.IsNullOrWhiteSpace(formula)) { fam.FamilyManager.SetFormula(fp, null); return; }
            if (formula.Length > 300) throw new RpcException(400, "La formula es demasiado larga (maximo 300 caracteres).");
            string unk; var refs = FormulaRefs(fam, formula, out unk);
            if (unk != null) throw new RpcException(400, "La formula usa '" + unk + "', que no es un parametro de la familia ni una funcion conocida (parametros: get_family_info).");
            foreach (var r in refs)
                if (DependsOn(fam, r, name, new HashSet<string>(StringComparer.OrdinalIgnoreCase)))
                    throw new RpcException(400, "La formula es circular: '" + r + "' depende de '" + name + "'.");
            try { fam.FamilyManager.SetFormula(fp, formula); }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException || ex is Autodesk.Revit.Exceptions.InvalidOperationException)
            { throw new RpcException(400, "Revit rechazo la formula '" + formula + "' para '" + name + "': " + ex.Message + " (usa + - * / ( ), nombres de parametro y numeros enteros; para decimales escribe p. ej. 1/2)."); }
        }

        private static object SetFamilyFormula(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            string name = GetString(p, "parameter").Trim();
            var fm = fam.FamilyManager;
            var fp = fm.get_Parameter(name) ?? throw new RpcException(400, "No existe el parametro '" + name + "' (get_family_info).");
            string formula = OptStr(p, "formula") ?? "";
            return InTransaction(fam, "Claude MCP: set_family_formula", () =>
            {
                EnsureCurrentType(fam, System.IO.Path.GetFileNameWithoutExtension(fam.Title));
                SetFormulaChecked(fam, fp, formula);
                fam.Regenerate();
                return new Dictionary<string, object> { ["parameter"] = name, ["formula"] = fp.Formula, ["value"] = ParamDisplay(fam, fp) };
            });
        }

        private static object ParamDisplay(Document fam, FamilyParameter fp)
        {
            var cur = fam.FamilyManager.CurrentType; if (cur == null) return null;
            try
            {
                var spec = fp.Definition.GetDataType();
                if (spec == SpecTypeId.Length) return Math.Round((cur.AsDouble(fp) ?? 0) * FtToM, 4);
                if (spec == SpecTypeId.Angle) return Math.Round((cur.AsDouble(fp) ?? 0) * 180 / Math.PI, 3);
                return null;
            }
            catch { return null; }
        }

        private static object SetFamilyType(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            string name = GetString(p, "name").Trim();
            var fm = fam.FamilyManager;
            var ft = fm.Types.Cast<FamilyType>().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new RpcException(400, "No existe el tipo '" + name + "'. Tipos: " + string.Join(", ", fm.Types.Cast<FamilyType>().Select(x => x.Name)));
            return InTransaction(fam, "Claude MCP: set_family_type", () =>
            {
                fm.CurrentType = ft;
                fam.Regenerate();
                return new Dictionary<string, object> { ["current_type"] = ft.Name };
            });
        }

        // ------------------------------------------------------------------ dimension numerica o gobernada por parametro
        private sealed class DimSpec
        {
            public double Ft;            // valor actual en pies (con signo)
            public FamilyParameter P;    // parametro que la gobierna (o null)
            public int Side = 1;         // -1 si se pidio "-Nombre"
        }

        private static double ParamFt(Document fam, FamilyParameter fp)
        {
            var cur = fam.FamilyManager.CurrentType;
            return cur?.AsDouble(fp) ?? 0;
        }

        private static DimSpec ParseDim(Document fam, JsonElement obj, string key, string what, bool allowSide, bool mustBePositive)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            var d = new DimSpec();
            if (v.ValueKind == JsonValueKind.Number)
            {
                double m = v.GetDouble();
                if (Math.Abs(m) > 1000) throw new RpcException(400, what + ": fuera de rango (max 1000 m).");
                d.Ft = m / FtToM;
            }
            else if (v.ValueKind == JsonValueKind.String)
            {
                string name = v.GetString().Trim();
                // Algunos clientes MCP envian los numeros de estos campos sin tipo fijo como texto ("0.70"): si el texto es un
                // numero y no hay un parametro con ese nombre, se toma como metros en lugar de fallar.
                if (fam.FamilyManager.get_Parameter(name) == null
                    && double.TryParse(name, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var asNum))
                {
                    if (Math.Abs(asNum) > 1000) throw new RpcException(400, what + ": fuera de rango (max 1000 m).");
                    d.Ft = asNum / FtToM;
                    if (mustBePositive && d.Ft < 0.003 / FtToM) throw new RpcException(400, what + ": debe ser mayor que 3 mm.");
                    return d;
                }
                if (allowSide && name.StartsWith("-")) { d.Side = -1; name = name.Substring(1).Trim(); }
                var fp = fam.FamilyManager.get_Parameter(name) ?? throw new RpcException(400, what + ": no existe el parametro '" + name + "' (add_family_parameter).");
                if (fp.Definition.GetDataType() != SpecTypeId.Length) throw new RpcException(400, what + ": el parametro '" + name + "' no es de tipo longitud.");
                d.P = fp; d.Ft = ParamFt(fam, fp) * d.Side;
            }
            else throw new RpcException(400, what + ": debe ser un numero (metros) o el nombre de un parametro de longitud.");
            if (mustBePositive && d.Ft < 0.003 / FtToM) throw new RpcException(400, what + ": debe ser mayor que 3 mm" + (d.P != null ? " (el parametro '" + d.P.Definition.Name + "' vale " + Math.Round(d.Ft * FtToM, 4) + " m)." : "."));
            return d;
        }

        private static string DimToken(Document fam, DimSpec d, ref int counter)
        {
            if (d.P != null) return d.P.Definition.Name;
            double mm = d.Ft * FtToM * 1000;
            if (Math.Abs(mm - Math.Round(mm)) < 1e-6) return ((long)Math.Round(mm)) + " mm";
            var fm = fam.FamilyManager;
            string n = "MCP cte " + (++counter);
            while (fm.get_Parameter(n) != null) n = "MCP cte " + (++counter);
            var fp = fm.AddParameter(n, GroupTypeId.Geometry, SpecTypeId.Length, false);
            fm.Set(fp, d.Ft);
            return n;
        }

        // ------------------------------------------------------------------ bloques (caja/cilindro) parametricos
        private static ReferencePlane PlaneAt(Document fam, View plan, int axis, double c, double ext, string name)
        {
            XYZ a = axis == 0 ? new XYZ(c, -ext, 0) : new XYZ(-ext, c, 0);
            XYZ b = axis == 0 ? new XYZ(c, ext, 0) : new XYZ(ext, c, 0);
            var rp = fam.FamilyCreate.NewReferencePlane(a, b, XYZ.BasisZ, plan);
            rp.Name = name;
            return rp;
        }

        private static ReferencePlane TemplateCenter(Document fam, View plan, int axis, double ext, string tag)
        {
            var c = CenterPlane(fam, axis == 0 ? XYZ.BasisX : XYZ.BasisY);
            if (c != null) return c;
            string name = "MCP centro " + (axis == 0 ? "X" : "Y");
            var ex = new FilteredElementCollector(fam).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>().FirstOrDefault(r => r.Name == name);
            return ex ?? PlaneAt(fam, plan, axis, 0, ext, name);
        }

        private static Dimension DimBetween(Document fam, View plan, int axis, double at, params ReferencePlane[] rps)
        {
            var ra = new ReferenceArray(); foreach (var r in rps) ra.Append(r.GetReference());
            var origins = rps.Select(r => axis == 0 ? r.GetPlane().Origin.X : r.GetPlane().Origin.Y).ToList();
            double lo = origins.Min(), hi = origins.Max();
            Line ln = axis == 0 ? Line.CreateBound(new XYZ(lo, at, 0), new XYZ(hi, at, 0)) : Line.CreateBound(new XYZ(at, lo, 0), new XYZ(at, hi, 0));
            return fam.FamilyCreate.NewDimension(plan, ln, ra);
        }

        private static object AddFamilyBlock(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            string shape = (OptStr(p, "shape") ?? "box").ToLowerInvariant();
            if (shape != "box" && shape != "cylinder") throw new RpcException(400, "shape: box o cylinder.");
            bool cyl = shape == "cylinder";
            bool solid = !(p.TryGetProperty("solid", out var sv) && sv.ValueKind == JsonValueKind.False);
            if (!p.TryGetProperty("size", out var size) || size.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Falta 'size': {x, y, z} (caja) o {diameter, z} (cilindro); numeros en metros o nombres de parametro.");
            var fm = fam.FamilyManager;
            EnsureCurrentTypeNoTx(fam);

            DimSpec sx = ParseDim(fam, size, cyl ? "diameter" : "x", cyl ? "size.diameter" : "size.x", false, true);
            DimSpec sy = cyl ? sx : ParseDim(fam, size, "y", "size.y", false, true);
            DimSpec sz = ParseDim(fam, size, "z", "size.z", false, true);
            if (sx == null || sy == null || sz == null) throw new RpcException(400, cyl ? "size necesita 'diameter' y 'z'." : "size necesita 'x', 'y' y 'z'.");
            JsonElement ctr = default; p.TryGetProperty("center", out ctr);
            DimSpec cx = ParseDim(fam, ctr, "x", "center.x", true, false) ?? new DimSpec();
            DimSpec cy = ParseDim(fam, ctr, "y", "center.y", true, false) ?? new DimSpec();
            DimSpec bz = ParseDim(fam, p, "base", "base", false, false) ?? new DimSpec();
            foreach (var d in new[] { cx, cy }) if (d.P != null && Math.Abs(d.Ft) < 1e-6) throw new RpcException(400, "El parametro '" + d.P.Definition.Name + "' vale 0: la posicion coincidiria con el centro; usa un valor distinto de 0.");

            var plan = new FilteredElementCollector(fam).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan)
                ?? throw new RpcException(400, "La plantilla de familia no tiene vista de planta.");
            string label = OptStr(p, "name") ?? "Bloque";
            if (label.Length > 40) throw new RpcException(400, "name: maximo 40 caracteres.");

            return InTransaction(fam, "Claude MCP: add_family_block", () =>
            {
                var mat = FamilyMaterial(fam, p);
                var notes = new List<string>();
                // parametro auxiliar de la cota final (base + altura); se crea antes de la geometria para no tocar formulas con el croquis ya restringido
                int cte = 0;
                FamilyParameter finParam = null;
                bool endDirect = bz.P == null && Math.Abs(bz.Ft) < 1e-9 && sz.P != null;
                if (!endDirect && (bz.P != null || sz.P != null))
                {
                    string n = "MCP fin " + label; int k = 1;
                    while (fm.get_Parameter(n) != null) n = "MCP fin " + label + " " + (++k);
                    finParam = fm.AddParameter(n, GroupTypeId.Geometry, SpecTypeId.Length, false);
                    string f = DimToken(fam, bz, ref cte) + " + " + DimToken(fam, sz, ref cte);
                    SetFormulaChecked(fam, finParam, f);
                    fam.Regenerate();
                    notes.Add("parametro auxiliar '" + n + "' = " + f);
                }
                double ext = Math.Max(Math.Abs(cx.Ft) + sx.Ft, Math.Abs(cy.Ft) + sy.Ft) + 2;
                string tag = "MCP " + Guid.NewGuid().ToString("N").Substring(0, 4) + " " + label;
                var rpL = PlaneAt(fam, plan, 0, cx.Ft - sx.Ft / 2, ext, tag + " izq");
                var rpR = PlaneAt(fam, plan, 0, cx.Ft + sx.Ft / 2, ext, tag + " der");
                ReferencePlane rpF = null, rpB = null;
                if (!cyl)
                {
                    rpF = PlaneAt(fam, plan, 1, cy.Ft - sy.Ft / 2, ext, tag + " frente");
                    rpB = PlaneAt(fam, plan, 1, cy.Ft + sy.Ft / 2, ext, tag + " fondo");
                }
                fam.Regenerate();

                // posicion del centro
                ReferencePlane cpx, cpy;
                bool offX = cx.P != null || Math.Abs(cx.Ft) > 1e-9, offY = cy.P != null || Math.Abs(cy.Ft) > 1e-9;
                var tcx = TemplateCenter(fam, plan, 0, ext, tag); var tcy = TemplateCenter(fam, plan, 1, ext, tag);
                cpx = offX ? PlaneAt(fam, plan, 0, cx.Ft, ext, tag + " centro X") : tcx;
                cpy = offY ? PlaneAt(fam, plan, 1, cy.Ft, ext, tag + " centro Y") : tcy;
                fam.Regenerate();
                double lineY = -ext + 0.4, lineX = ext - 0.4;
                try
                {
                    if (offX && cx.P != null) DimBetween(fam, plan, 0, lineY + 0.2, tcx, cpx).FamilyLabel = cx.P;
                    if (offY && cy.P != null) DimBetween(fam, plan, 1, lineX - 0.2, tcy, cpy).FamilyLabel = cy.P;
                    DimBetween(fam, plan, 0, lineY + 0.4, rpL, cpx, rpR).AreSegmentsEqual = true;
                    if (sx.P != null) DimBetween(fam, plan, 0, lineY, rpL, rpR).FamilyLabel = sx.P;
                    if (!cyl)
                    {
                        DimBetween(fam, plan, 1, lineX - 0.4, rpF, cpy, rpB).AreSegmentsEqual = true;
                        if (sy.P != null) DimBetween(fam, plan, 1, lineX, rpF, rpB).FamilyLabel = sy.P;
                    }
                }
                catch (Exception ex) { throw new RpcException(500, "No se pudieron fijar las cotas del bloque (" + ex.GetType().Name + ": " + ex.Message + ")."); }

                // geometria
                double z0 = bz.Ft, h = sz.Ft;
                CurveArray loop = new CurveArray();
                if (cyl)
                {
                    var cc = new XYZ(cx.Ft, cy.Ft, 0); double rr = sx.Ft / 2;   // dos semicirculos (asi Revit amarra sus extremos a los planos)
                    loop.Append(Arc.Create(cc + new XYZ(rr, 0, 0), cc - new XYZ(rr, 0, 0), cc + new XYZ(0, rr, 0)));
                    loop.Append(Arc.Create(cc - new XYZ(rr, 0, 0), cc + new XYZ(rr, 0, 0), cc - new XYZ(0, rr, 0)));
                }
                else
                {
                    var pts = new[] { new XYZ(cx.Ft - sx.Ft / 2, cy.Ft - sy.Ft / 2, 0), new XYZ(cx.Ft + sx.Ft / 2, cy.Ft - sy.Ft / 2, 0), new XYZ(cx.Ft + sx.Ft / 2, cy.Ft + sy.Ft / 2, 0), new XYZ(cx.Ft - sx.Ft / 2, cy.Ft + sy.Ft / 2, 0) };
                    for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % 4]));
                }
                var arr = new CurveArrArray(); arr.Append(loop);
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                var ext3 = fam.FamilyCreate.NewExtrusion(solid, arr, sp, h);   // con z0 + h fallaba si la pieza termina justo en z = 0
                fam.Regenerate();
                var pStart = ext3.get_Parameter(BuiltInParameter.EXTRUSION_START_PARAM); var pEnd = ext3.get_Parameter(BuiltInParameter.EXTRUSION_END_PARAM);
                void SetIf(Parameter q, double val) { if (q != null && !q.IsReadOnly) q.Set(val); }
                if (z0 > 0) { SetIf(pEnd, z0 + h); SetIf(pStart, z0); }   // orden: que inicio y fin nunca coincidan a medio camino
                else { SetIf(pStart, z0); SetIf(pEnd, z0 + h); }

                int aligned = 0;
                foreach (var id in ext3.Sketch.GetAllElements())
                {
                    var mc = fam.GetElement(id) as ModelCurve; if (mc == null) continue;
                    try
                    {
                        if (cyl && mc.GeometryCurve is Arc arc)
                        {
                            for (int k = 0; k < 2; k++)
                            {
                                var e = arc.GetEndPoint(k);
                                fam.FamilyCreate.NewAlignment(plan, (e.X > cx.Ft ? rpR : rpL).GetReference(), arc.GetEndPointReference(k)); aligned++;   // x: extremo sobre el plano izq./der.
                                fam.FamilyCreate.NewAlignment(plan, cpy.GetReference(), arc.GetEndPointReference(k)); aligned++;                          // y: sobre el plano central
                            }
                            // Sin cota de diametro: los extremos de ambos arcos ya quedan amarrados a los planos izq./der.
                            // (cuya separacion controla sx.P) y al plano central Y, lo que fija el diametro. Revit ademas
                            // no permite bloquear cotas radiales/de diametro (IsLocked lanzaba InvalidOperationException).
                        }
                        else if (mc.GeometryCurve is Line ln)
                        {
                            var mid = (ln.GetEndPoint(0) + ln.GetEndPoint(1)) / 2;
                            var target = Math.Abs(ln.Direction.Y) > 0.99 ? (mid.X < cx.Ft ? rpL : rpR) : (mid.Y < cy.Ft ? rpF : rpB);
                            fam.FamilyCreate.NewAlignment(plan, target.GetReference(), ln.Reference); aligned++;
                        }
                    }
                    catch (Exception ex) { notes.Add("alineacion fallida: " + ex.GetType().Name + ": " + ex.Message); }
                }
                if (aligned < (cyl ? 8 : 4)) throw new RpcException(500, "No se pudo amarrar la forma a los planos de referencia (" + aligned + " alineaciones). " + string.Join(" | ", notes.Distinct()));

                // cota y altura (z)
                if (bz.P != null && pStart != null) fm.AssociateElementParameterToFamilyParameter(pStart, bz.P);
                if (pEnd != null)
                {
                    if (endDirect) fm.AssociateElementParameterToFamilyParameter(pEnd, sz.P);
                    else if (finParam != null) fm.AssociateElementParameterToFamilyParameter(pEnd, finParam);
                }
                if (solid) ApplyFormMaterial(fam, ext3, mat);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(ext3, cyl ? "cylinder" : "block", solid);
                if (!solid) res["cuts"] = CutSolidsWithVoid(fam, ext3, notes);
                var bb = ext3.get_BoundingBox(null);
                res["center_m"] = bb == null ? null : new[] { Math.Round((bb.Max.X + bb.Min.X) / 2 * FtToM, 3), Math.Round((bb.Max.Y + bb.Min.Y) / 2 * FtToM, 3), Math.Round((bb.Max.Z + bb.Min.Z) / 2 * FtToM, 3) };
                res["aligned_edges"] = aligned; res["notes"] = notes;
                return res;
            });
        }

        private static void EnsureCurrentTypeNoTx(Document fam)
        {
            if (fam.FamilyManager.CurrentType == null)
                throw new RpcException(409, "La familia aun no tiene ningun tipo: crea primero un parametro (add_family_parameter) o usa add_family_box.");
        }

        // ------------------------------------------------------------------ barrido y fusion
        private static List<XYZ> PathPoints(JsonElement p, double z)
        {
            if (!p.TryGetProperty("path", out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < 2 || a.GetArrayLength() > 50)
                throw new RpcException(400, "'path' debe ser una lista de 2 a 50 puntos [x, y] en metros.");
            var pts = PolygonPoints(p, "path", z, 2, 50);
            for (int i = 0; i + 1 < pts.Count; i++)
                if (pts[i].DistanceTo(pts[i + 1]) < 0.01) throw new RpcException(400, "Dos puntos consecutivos del recorrido estan a menos de 1 cm.");
            return pts;
        }

        private static object AddFamilySweep(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            double z = OptNum(p, "base_m", 0) / FtToM;
            if (Math.Abs(z) > 500 / FtToM) throw new RpcException(400, "base_m fuera de rango.");
            bool solid = !(p.TryGetProperty("solid", out var sv) && sv.ValueKind == JsonValueKind.False);
            var pts = PathPoints(p, z);
            if (!p.TryGetProperty("profile", out var pr) || pr.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Falta 'profile' {shape: rectangle (width_m, height_m) | circle (radius_m)}.");
            string shape = (OptStr(pr, "shape") ?? "").ToLowerInvariant();
            // El perfil se dibuja en coordenadas LOCALES alrededor del origen (x = horizontal, y = vertical respecto al recorrido);
            // Revit lo coloca en el punto inicial del recorrido, perpendicular a el.
            var u = XYZ.BasisX; var v = XYZ.BasisY;
            var prof = new CurveArray();
            XYZ o = XYZ.Zero;
            if (shape == "rectangle")
            {
                double w = OptNum(pr, "width_m", 0) / FtToM / 2, hh = OptNum(pr, "height_m", 0) / FtToM / 2;
                if (w < 0.0015 / FtToM || hh < 0.0015 / FtToM || w > 50 / FtToM || hh > 50 / FtToM) throw new RpcException(400, "rectangle: width_m y height_m entre 0.003 y 100.");
                var c = new[] { o - u * w - v * hh, o + u * w - v * hh, o + u * w + v * hh, o - u * w + v * hh };
                for (int i = 0; i < 4; i++) prof.Append(Line.CreateBound(c[i], c[(i + 1) % 4]));
            }
            else if (shape == "circle")
            {
                double r = OptNum(pr, "radius_m", 0) / FtToM;
                if (r < 0.0015 / FtToM || r > 50 / FtToM) throw new RpcException(400, "circle: radius_m entre 0.0015 y 50.");
                prof.Append(Arc.Create(o, r, 0, 2 * Math.PI, u, v));
            }
            else throw new RpcException(400, "profile.shape: rectangle o circle.");
            var path = new CurveArray();
            for (int i = 0; i + 1 < pts.Count; i++) path.Append(Line.CreateBound(pts[i], pts[i + 1]));
            return InTransaction(fam, "Claude MCP: add_family_sweep", () =>
            {
                var mat = FamilyMaterial(fam, p);
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
                var loops = new CurveArrArray(); loops.Append(prof);
                var sweepProfile = fam.Application.Create.NewCurveLoopsProfile(loops);
                var sw = fam.FamilyCreate.NewSweep(solid, path, sp, sweepProfile, 0, ProfilePlaneLocation.Start);
                if (solid) ApplyFormMaterial(fam, sw, mat);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(sw, "sweep", solid);
                if (!solid) { var notes = new List<string>(); res["cuts"] = CutSolidsWithVoid(fam, sw, notes); if (notes.Count > 0) res["notes"] = notes; }
                return res;
            });
        }

        private static CurveArray BlendLoop(JsonElement pr, double z, out string kind, out int count)
        {
            if (pr.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Falta 'bottom'/'top' {shape: rectangle|circle|polygon, ...}.");
            // Mismo lector que las extrusiones: rectangle / circle / polygon, 'center' y 'fillet_m' (esquinas con arco).
            var ca = ProfileCurves(pr, (u, v) => new XYZ(u, v, z), out kind);
            count = ca.Size;
            return ca;
        }

        private static object AddFamilyBlend(Document fam, JsonElement p)
        {
            RequireFamilyDoc(fam);
            double h = OptNum(p, "height_m", 1) / FtToM, z = OptNum(p, "base_m", 0) / FtToM;
            if (h < 0.003 / FtToM || h > 500 / FtToM) throw new RpcException(400, "height_m entre 0.003 y 1000.");
            if (Math.Abs(z) > 500 / FtToM) throw new RpcException(400, "base_m fuera de rango.");
            bool solid = !(p.TryGetProperty("solid", out var sv) && sv.ValueKind == JsonValueKind.False);
            p.TryGetProperty("bottom", out var jb); p.TryGetProperty("top", out var jt);
            string kb, kt; int nb, nt;
            var bottom = BlendLoop(jb, z, out kb, out nb);
            var top = BlendLoop(jt, z + h, out kt, out nt);
            if (kb != kt || nb != nt) throw new RpcException(400, "El perfil inferior y el superior deben tener la misma forma (rectangle con rectangle, circle con circle, polygon con el mismo numero de puntos).");
            return InTransaction(fam, "Claude MCP: add_family_blend", () =>
            {
                var mat = FamilyMaterial(fam, p);
                var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z)));
                var bl = fam.FamilyCreate.NewBlend(solid, top, bottom, sp);
                if (solid) ApplyFormMaterial(fam, bl, mat);
                fam.Regenerate();
                var res = (Dictionary<string, object>)FormResult(bl, "blend", solid);
                if (!solid) { var notes = new List<string>(); res["cuts"] = CutSolidsWithVoid(fam, bl, notes); if (notes.Count > 0) res["notes"] = notes; }
                return res;
            });
        }
    }
}
