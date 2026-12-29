// RevitMcp: planos arquitectonicos. create_room_separation, create_dimension_chain, create_spot_elevation, edit_floor_boundary,
// join_elements y replace_text (cotas en cadena, niveles N.P.T., limites de habitacion y correcciones de texto).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static double[] NumList(JsonElement a, string key, int n)
        {
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != n || a.EnumerateArray().Any(q => q.ValueKind != JsonValueKind.Number || Math.Abs(q.GetDouble()) > 10000))
                throw new RpcException(400, "'" + key + "' debe tener " + n + " numeros en metros.");
            return a.EnumerateArray().Select(q => q.GetDouble()).ToArray();
        }

        private static ViewPlan PlanOf(Document doc, Level level) =>
            new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == level.Id)
            ?? throw new RpcException(400, "El nivel '" + level.Name + "' no tiene vista de planta.");

        // ---------------------------------------------------------------- limites de habitacion
        private static object CreateRoomSeparation(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            if (!p.TryGetProperty("lines", out var ls) || ls.ValueKind != JsonValueKind.Array || ls.GetArrayLength() == 0 || ls.GetArrayLength() > 100) throw new RpcException(400, "'lines': 1 a 100 tramos {start, end}.");
            var plan = PlanOf(doc, level); var ca = new CurveArray();
            foreach (var l in ls.EnumerateArray())
            {
                var a = GetPoint(l, "start", level.Elevation); var b = GetPoint(l, "end", level.Elevation);
                if (a.DistanceTo(b) < .05) throw new RpcException(400, "Un limite de habitacion es demasiado corto.");
                ca.Append(Line.CreateBound(a, b));
            }
            return InTransaction(doc, "Claude MCP: create_room_separation", () =>
            {
                var sp = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, level.Elevation)));
                var made = doc.Create.NewRoomBoundaryLines(sp, ca, plan).Cast<Element>().Select(e => e.Id.Value).ToList();
                return new Dictionary<string, object> { ["ids"] = made, ["level"] = level.Name, ["note"] = "Las lineas se ven en todas las plantas del nivel; ocultalas con set_elements_visibility o la categoria RoomSeparationLines." };
            });
        }

        // ---------------------------------------------------------------- estilo de cota en metros
        private static void MetricFormat(DimensionType t, string units, bool plus)
        {
            var fo = new FormatOptions(units == "mm" ? UnitTypeId.Millimeters : units == "cm" ? UnitTypeId.Centimeters : UnitTypeId.Meters) { UseDefault = false };
            fo.Accuracy = units == "mm" ? 1 : units == "cm" ? .1 : .01;
            if (plus && fo.CanUsePlusPrefix()) fo.UsePlusPrefix = true;
            t.SetUnitsFormatOptions(fo);
        }

        private static DimensionType DimTypeFor(Document doc, ElementTypeGroup grp, string label, string units, double mm, bool plus, Action<DimensionType> extra)
        {
            string name = "MCP " + label + " " + units + (mm > 0 ? " " + mm.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " mm" : "");
            var have = new FilteredElementCollector(doc).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(t => t.Name == name);
            if (have != null) return have;
            var b = doc.GetElement(doc.GetDefaultElementTypeId(grp)) as DimensionType ?? throw new RpcException(400, "El proyecto no tiene un tipo de cota por defecto para " + label + ".");
            var n = (DimensionType)b.Duplicate(name);
            MetricFormat(n, units, plus);
            if (mm > 0) n.get_Parameter(BuiltInParameter.TEXT_SIZE)?.Set(mm / 304.8);
            extra?.Invoke(n);
            return n;
        }

        private sealed class DimRef { public Reference Ref; public double At; public int Rank; public double Away; public string What; }

        private static IEnumerable<PlanarFace> FacesOf(Element el)
        {
            var g = el.get_Geometry(new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Medium });
            if (g == null) yield break;
            foreach (var s in g.OfType<Solid>()) foreach (Face f in s.Faces) if (f is PlanarFace pf && pf.Reference != null) yield return pf;
        }

        /// <summary>Todo lo acotable de la vista cuyo plano es perpendicular a 'dir': caras de muros, losas y cubiertas, niveles, rejillas y centros o bordes de puertas y ventanas.</summary>
        private static List<DimRef> DimRefs(Document doc, View view, XYZ dir, XYZ other, double line, HashSet<long> only)
        {
            var res = new List<DimRef>();
            void Add(Reference r, double at, int rank, double away, string what) { if (r != null) res.Add(new DimRef { Ref = r, At = at, Rank = rank, Away = away, What = what }); }
            foreach (var el in new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType())
            {
                if (only != null && !only.Contains(el.Id.Value)) continue;
                if (el is Level lv) { if (Math.Abs(dir.Z) > .99) Add(lv.GetPlaneReference(), lv.Elevation * dir.Z, 0, 0, "nivel " + lv.Name); continue; }
                if (el is Grid gr) { if (gr.Curve is Line gl && Math.Abs(gl.Direction.DotProduct(dir)) < 1e-6 && Math.Abs(dir.Z) < .01) Add(new Reference(gr), gl.Origin.DotProduct(dir), 0, 0, "rejilla " + gr.Name); continue; }
                if (el is FamilyInstance fi && (el.Category?.BuiltInCategory == BuiltInCategory.OST_Doors || el.Category?.BuiltInCategory == BuiltInCategory.OST_Windows) && fi.Location is LocationPoint lp && Math.Abs(fi.HandOrientation.DotProduct(dir)) > .999)
                {
                    double c = lp.Point.DotProduct(dir), away = Math.Abs(lp.Point.DotProduct(other) - line);
                    double w = 0;
                    foreach (var k in new[] { BuiltInParameter.DOOR_WIDTH, BuiltInParameter.WINDOW_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM })
                        if (w <= 0) w = fi.Symbol.get_Parameter(k)?.AsDouble() ?? fi.get_Parameter(k)?.AsDouble() ?? 0;
                    Add(fi.GetReferences(FamilyInstanceReferenceType.CenterLeftRight).FirstOrDefault(), c, 1, away, "centro de " + fi.Name);
                    if (w > 0)
                    {
                        // 'izquierda' y 'derecha' dependen de como se dibujo la familia: se dan las dos y luego se comprueba el valor de la cota
                        foreach (var k in new[] { FamilyInstanceReferenceType.Left, FamilyInstanceReferenceType.Right })
                            foreach (var s in new[] { -1, 1 }) Add(fi.GetReferences(k).FirstOrDefault(), c + s * w / 2, 1, away, "borde de " + fi.Name);
                    }
                    continue;
                }
                // lineas de detalle de la propia vista: ultimo recurso para acotar lo que Revit no deja (p. ej. el arranque de una escalera)
                if (el is DetailLine dl && dl.GeometryCurve is Line g0 && Math.Abs(g0.Direction.DotProduct(dir)) < 1e-6)
                {
                    Add(dl.GeometryCurve.Reference, g0.Origin.DotProduct(dir), 4, Math.Abs(((g0.GetEndPoint(0) + g0.GetEndPoint(1)) / 2).DotProduct(other) - line), "linea de detalle " + el.Id.Value);
                    continue;
                }
                bool stair = el is Autodesk.Revit.DB.Architecture.StairsRun || el is Autodesk.Revit.DB.Architecture.StairsLanding;
                if (!(el is Wall || el is Floor || el is RoofBase || el is Ceiling || stair)) continue;
                foreach (var f in FacesOf(el))
                {
                    if (Math.Abs(Math.Abs(f.FaceNormal.DotProduct(dir)) - 1) > 1e-6) continue;
                    var bb = f.GetBoundingBox(); var m = f.Evaluate((bb.Min + bb.Max) / 2);
                    Add(f.Reference, f.Origin.DotProduct(dir), stair ? 3 : 2, Math.Abs(m.DotProduct(other) - line), (el.Category?.Name ?? "") + " " + el.Id.Value);
                }
            }
            return res;
        }

        private static object CreateDimensionChain(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.IsTemplate || !(view is ViewPlan || view is ViewSection)) throw new RpcException(400, "Las cotas en cadena van en plantas, cortes o alzados.");
            string axis = GetString(p, "axis").ToLowerInvariant();
            var dir = axis == "x" ? XYZ.BasisX : axis == "y" ? XYZ.BasisY : axis == "z" ? XYZ.BasisZ : throw new RpcException(400, "axis: x, y o z.");
            var vd = view.ViewDirection;
            if (Math.Abs(vd.DotProduct(dir)) > 1e-6) throw new RpcException(400, "Esa vista no muestra el eje " + axis + " de frente.");
            var other = new[] { XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ }.FirstOrDefault(q => Math.Abs(q.DotProduct(dir)) < .01 && Math.Abs(q.DotProduct(vd)) < 1e-6) ?? throw new RpcException(400, "La vista esta girada respecto a los ejes del modelo.");
            if (!p.TryGetProperty("at", out var av) || av.ValueKind != JsonValueKind.Array || av.GetArrayLength() < 2 || av.GetArrayLength() > 60) throw new RpcException(400, "'at': 2 a 60 posiciones en metros sobre el eje.");
            var at = NumList(av, "at", av.GetArrayLength()).OrderBy(q => q).Select(q => q / FtToM).ToList();
            for (int i = 1; i < at.Count; i++) if (at[i] - at[i - 1] < .003) throw new RpcException(400, "'at' tiene posiciones repetidas.");
            double line = GetDouble0(p, "line_at") / FtToM, tol = OptNum(p, "tolerance_m", .005) / FtToM, mm = OptNum(p, "text_mm", 0);
            string units = OptStr(p, "units") ?? "m"; if (units != "m" && units != "cm" && units != "mm") throw new RpcException(400, "units: m, cm o mm.");
            HashSet<long> only = p.TryGetProperty("element_ids", out _) ? new HashSet<long>(GetIds(p, "element_ids", 500)) : null;
            double z = view is ViewPlan vp ? (vp.GenLevel?.Elevation ?? 0) : view.Origin.DotProduct(vd);
            XYZ Pt(double a, double o) => dir * a + other * o + (view is ViewPlan ? XYZ.BasisZ : vd) * z;
            var all = DimRefs(doc, view, dir, other, line, only);
            var pick = new List<List<DimRef>>();
            foreach (var a in at)
            {
                var c = all.Where(r => Math.Abs(r.At - a) <= tol).OrderBy(r => r.Rank).ThenBy(r => Math.Round(Math.Abs(r.At - a), 4)).ThenBy(r => r.Away).ToList();
                if (c.Count == 0)
                {
                    var near = all.OrderBy(r => Math.Abs(r.At - a)).Take(3).Select(r => Math.Round(r.At * FtToM, 3) + " (" + r.What + ")");
                    throw new RpcException(400, "No hay nada que acotar en " + axis + " = " + Math.Round(a * FtToM, 3) + " m. Lo mas cercano: " + string.Join(", ", near) + ".");
                }
                pick.Add(c);
            }
            return InTransaction(doc, "Claude MCP: create_dimension_chain", () =>
            {
                var type = DimTypeFor(doc, ElementTypeGroup.LinearDimensionType, "cota", units, mm, false, null);
                var ln = Line.CreateBound(Pt(at[0], line), Pt(at[at.Count - 1], line));
                Dimension Make(int[] ix)
                {
                    var ra = new ReferenceArray(); for (int i = 0; i < pick.Count; i++) ra.Append(pick[i][ix[i]].Ref);
                    var d = doc.Create.NewDimension(view, ln, ra, type); doc.Regenerate(); return d;
                }
                double[] Values(Dimension d) => d.NumberOfSegments == 0 ? new[] { d.Value ?? -1 } : d.Segments.Cast<DimensionSegment>().Select(s => s.Value ?? -1).ToArray();
                double Worst(double[] v) { if (v.Length != at.Count - 1) return 1e9; double w = 0; for (int i = 0; i < v.Length; i++) w = Math.Max(w, Math.Abs(v[i] - (at[i + 1] - at[i]))); return w; }
                // si la cota no mide lo pedido (p. ej. borde izquierdo por derecho de una puerta) se prueba la siguiente referencia de cada punto
                var sel = new int[pick.Count]; Dimension dim = null; string why = null; double worst = 1e9;
                for (int turn = 0; turn < 8 && worst > 2 * tol + .002; turn++)
                {
                    if (dim != null) { doc.Delete(dim.Id); dim = null; }
                    try { dim = Make(sel); worst = Worst(Values(dim)); } catch (Exception ex) when (!(ex is RpcException)) { why = ex.Message; worst = 1e9; }
                    if (worst <= 2 * tol + .002) break;
                    int bad = 0;
                    if (dim != null && Values(dim).Length == at.Count - 1) { var v = Values(dim); for (int i = 0; i < v.Length; i++) if (Math.Abs(v[i] - (at[i + 1] - at[i])) > 2 * tol + .002) { bad = i > 0 || pick[i].Count == sel[i] + 1 ? i + 1 : i; break; } }
                    int tried = 0; while (tried++ < pick.Count && sel[bad] + 1 >= pick[bad].Count) bad = (bad + 1) % pick.Count;
                    if (sel[bad] + 1 >= pick[bad].Count) break;
                    sel[bad]++;
                }
                if (dim == null || worst > 2 * tol + .002)
                    throw new RpcException(400, "Revit no pudo acotar esas posiciones" + (why != null ? ": " + why : ": la cota mide otra cosa (" + (dim == null ? "?" : string.Join(", ", Values(dim).Select(v => Math.Round(v * FtToM, 3)))) + ").") + " Usa 'element_ids' para elegir los elementos.");
                // textos que no caben en su tramo: se levantan sobre la linea
                double size = (type.get_Parameter(BuiltInParameter.TEXT_SIZE)?.AsDouble() ?? .008) * view.Scale; int lifted = 0;
                if (dim.NumberOfSegments > 0 && !(p.TryGetProperty("lift_small", out var ls) && ls.ValueKind == JsonValueKind.False))
                {
                    double sgn = OptNum(p, "lift_side", 1) < 0 ? -1 : 1; bool up = false;
                    foreach (DimensionSegment s in dim.Segments)
                    {
                        if ((s.Value ?? 0) > size * 2.6) { up = false; continue; }
                        try { s.TextPosition = s.TextPosition + other * (sgn * size * (up ? 2.6 : 1.3)); lifted++; up = !up; } catch (Exception) { }
                    }
                }
                return new Dictionary<string, object>
                {
                    ["id"] = dim.Id.Value, ["values_m"] = Values(dim).Select(v => Math.Round(v * FtToM, 4)).ToArray(), ["total_m"] = Math.Round((at[at.Count - 1] - at[0]) * FtToM, 4),
                    ["references"] = pick.Select((c, i) => c[sel[i]].What).ToArray(), ["lifted"] = lifted,
                };
            });
        }

        // ---------------------------------------------------------------- niveles (N.P.T.)
        private static object CreateSpotElevation(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.IsTemplate || !(view is ViewPlan || view is ViewSection)) throw new RpcException(400, "Las cotas de nivel van en plantas, cortes o alzados.");
            if (!p.TryGetProperty("points", out var ps) || ps.ValueKind != JsonValueKind.Array || ps.GetArrayLength() == 0 || ps.GetArrayLength() > 60) throw new RpcException(400, "'points': 1 a 60 puntos.");
            var pts = ps.EnumerateArray().Select(q => NumList(q, "points", 2)).ToList();
            string prefix = p.TryGetProperty("prefix", out var pv) && pv.ValueKind == JsonValueKind.String ? pv.GetString() : "N.P.T. ", units = OptStr(p, "units") ?? "m", sym = OptStr(p, "symbol");
            if (prefix.Length > 30) throw new RpcException(400, "prefix: maximo 30 caracteres."); double mm = OptNum(p, "text_mm", 0);
            var vd = view.ViewDirection; bool plan = view is ViewPlan;
            var hor = plan ? null : Math.Abs(view.RightDirection.X) > .999 ? XYZ.BasisX : Math.Abs(view.RightDirection.Y) > .999 ? XYZ.BasisY : throw new RpcException(400, "El corte esta girado respecto a los ejes del modelo.");
            var hosts = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().Where(e => e is Floor || e is RoofBase || e is Wall || e is Autodesk.Revit.DB.Architecture.TopographySurface || e is Toposolid).ToList();
            var faces = hosts.SelectMany(e => FacesOf(e).Where(f => f.FaceNormal.Z > .999).Select(f => (e, f))).ToList();
            double tol = OptNum(p, "tolerance_m", .02) / FtToM;
            var jobs = new List<(Reference r, XYZ at, string host)>();
            bool onLevels = p.TryGetProperty("on_levels", out var ol) && ol.ValueKind == JsonValueKind.True;
            if (onLevels && plan) throw new RpcException(400, "'on_levels' es para cortes y alzados.");
            var levels = onLevels ? new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<Level>().ToList() : null;
            foreach (var q in pts)
            {
                if (onLevels)
                {
                    var lv = levels.FirstOrDefault(l => Math.Abs(l.ProjectElevation - q[1] / FtToM) <= tol) ?? throw new RpcException(400, "En esa vista no hay un nivel a " + q[1] + " m.");
                    var o = hor * (q[0] / FtToM) + vd * view.Origin.DotProduct(vd); jobs.Add((lv.GetPlaneReference(), new XYZ(o.X, o.Y, lv.ProjectElevation), "nivel " + lv.Name)); continue;
                }
                double a = q[0] / FtToM, b = q[1] / FtToM; (Element e, PlanarFace f, XYZ hit) best = (null, null, null);
                foreach (var (e, f) in faces)
                {
                    if (plan && e is Wall) continue;
                    XYZ probe;
                    if (plan) probe = new XYZ(a, b, f.Origin.Z);
                    else { if (Math.Abs(f.Origin.Z - b) > tol) continue; probe = hor * a + vd * (view.Origin.DotProduct(vd) - .02) ; probe = new XYZ(probe.X, probe.Y, f.Origin.Z); }
                    var ir = f.Project(probe); if (ir == null || ir.Distance > .003 || !f.IsInside(ir.UVPoint)) continue;
                    if (best.f == null || f.Origin.Z > best.f.Origin.Z) best = (e, f, probe);
                }
                if (best.f == null) throw new RpcException(400, "En el punto [" + q[0] + ", " + q[1] + "] no hay cara superior de losa visible en esa vista" + (plan ? "." : " a esa altura (los puntos de un corte son [x o y del modelo, altura])."));
                jobs.Add((best.f.Reference, best.hit, (best.e.Category?.Name ?? "") + " " + best.e.Id.Value));
            }
            return InTransaction(doc, "Claude MCP: create_spot_elevation", () =>
            {
                var type = DimTypeFor(doc, ElementTypeGroup.SpotElevationType, "nivel " + prefix.Trim() + (sym != null ? " " + sym : ""), units, mm, true, t =>
                {
                    t.get_Parameter(BuiltInParameter.SPOT_ELEV_IND_ELEVATION)?.Set(prefix);
                    t.get_Parameter(BuiltInParameter.SPOT_ELEV_IND_TYPE)?.Set(0);
                    if (sym != null)
                    {
                        var s = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_SpotElevSymbols).WhereElementIsElementType().FirstOrDefault(x => x.Name.IndexOf(sym, StringComparison.OrdinalIgnoreCase) >= 0)
                            ?? throw new RpcException(400, "No hay un simbolo de nivel '" + sym + "'. Disponibles: " + string.Join(", ", new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_SpotElevSymbols).WhereElementIsElementType().Select(x => x.Name)));
                        t.get_Parameter(BuiltInParameter.SPOT_ELEV_SYMBOL)?.Set(s.Id);
                    }
                });
                var made = new List<object>();
                foreach (var (r, at, host) in jobs)
                {
                    var sd = doc.Create.NewSpotElevation(view, r, at, at, at, at, false) ?? throw new RpcException(400, "Revit no creo la cota de nivel.");
                    sd.ChangeTypeId(type.Id); doc.Regenerate();
                    // Lo que de verdad rotula Revit: no se da por bueno el punto pedido
                    double shown = sd.get_Parameter(BuiltInParameter.SPOT_ELEV_SINGLE_OR_UPPER_VALUE)?.AsDouble() ?? at.Z;
                    made.Add(new Dictionary<string, object> { ["id"] = sd.Id.Value, ["elevation_m"] = Math.Round(shown * FtToM, 3), ["host"] = host });
                }
                return new Dictionary<string, object> { ["count"] = made.Count, ["spots"] = made, ["type"] = type.Name };
            });
        }

        // ---------------------------------------------------------------- losas y uniones
        private static object EditFloorBoundary(Document doc, JsonElement p)
        {
            var fl = GetElement(doc, GetLong(p, "floor_id")) as Floor ?? throw new RpcException(400, "floor_id no es un suelo.");
            var sk = doc.GetElement(fl.SketchId) as Sketch ?? throw new RpcException(400, "Ese suelo no tiene boceto editable.");
            double z = sk.SketchPlane.GetPlane().Origin.Z; var pts = GetBoundary(p, "boundary", z);
            double Area() => (fl.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0) * SqFtToSqM;
            double before = Area();
            if (sk.Profile.Size > 1) throw new RpcException(400, "Ese suelo tiene huecos o varios contornos en su boceto; editalo en Revit.");
            // Solo los bordes: el boceto de un suelo estructural lleva ademas la linea de direccion de luz, que no se debe borrar
            var edges = new List<ModelCurve>(); foreach (Curve q in sk.Profile.get_Item(0)) if (q.Reference != null && doc.GetElement(q.Reference.ElementId) is ModelCurve mc) edges.Add(mc);
            int n = pts.Count; bool same = edges.Count == n && edges.All(q => q.GeometryCurve is Line);
            if (!same && fl.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL)?.AsInteger() == 1)
                throw new RpcException(400, "Es un suelo estructural: solo se puede ajustar conservando el numero de lados (" + edges.Count + "). Para otra forma editalo en Revit o crea otro suelo.");
            var target = new Line[n]; for (int i = 0; i < n; i++) target[i] = Line.CreateBound(pts[i], pts[(i + 1) % n]);
            var map = new Line[n];
            if (same)
            {
                // Cada borde pasa al lado nuevo mas parecido, respetando el orden (en cualquier sentido)
                double best = double.MaxValue;
                for (int dir = 1; dir >= -1; dir -= 2) for (int k = 0; k < n; k++)
                {
                    double d = 0; for (int i = 0; i < n; i++) d += edges[i].GeometryCurve.Evaluate(0.5, true).DistanceTo(target[((k + dir * i) % n + n) % n].Evaluate(0.5, true));
                    if (d < best - 1e-9) { best = d; for (int i = 0; i < n; i++) map[i] = target[((k + dir * i) % n + n) % n]; }
                }
            }
            bool committing = false;
            using (var scope = new SketchEditScope(doc, "Claude MCP: edit_floor_boundary"))
            {
                scope.Start(sk.Id);
                try
                {
                    InTransaction<object>(doc, "Claude MCP: edit_floor_boundary", () =>
                    {
                        if (same)
                            for (int i = 0; i < n; i++)
                            {
                                var old = edges[i].GeometryCurve; var nw = map[i];
                                if ((old.GetEndPoint(1) - old.GetEndPoint(0)).DotProduct(nw.GetEndPoint(1) - nw.GetEndPoint(0)) < 0) nw = Line.CreateBound(nw.GetEndPoint(1), nw.GetEndPoint(0));
                                if (old.GetEndPoint(0).DistanceTo(nw.GetEndPoint(0)) > 1e-7 || old.GetEndPoint(1).DistanceTo(nw.GetEndPoint(1)) > 1e-7) edges[i].SetGeometryCurve(nw, true);
                            }
                        else
                        {
                            doc.Delete(edges.Select(q => q.Id).ToList());
                            foreach (var q in target) doc.Create.NewModelCurve(q, sk.SketchPlane);
                        }
                        return null;
                    });
                    committing = true; scope.Commit(new QuietFailures());
                }
                // Si fallo el propio Commit, Revit ya deshizo la edicion: cancelar otra vez lo cierra de golpe
                catch { if (!committing && scope.IsActive) scope.Cancel(); throw; }
            }
            return new Dictionary<string, object> { ["id"] = fl.Id.Value, ["area_before_m2"] = Math.Round(before, 3), ["area_m2"] = Math.Round(Area(), 3) };
        }

        private static object JoinElements(Document doc, JsonElement p)
        {
            var a = GetElement(doc, GetLong(p, "element_id")); var ids = GetIds(p, "element_ids", 200);
            bool cut = !(p.TryGetProperty("cuts", out var cv) && cv.ValueKind == JsonValueKind.False);
            return InTransaction(doc, "Claude MCP: join_elements", () =>
            {
                var ok = new List<long>(); var no = new List<object>();
                foreach (var id in ids)
                {
                    var b = GetElement(doc, id);
                    try
                    {
                        if (!JoinGeometryUtils.AreElementsJoined(doc, a, b)) JoinGeometryUtils.JoinGeometry(doc, a, b);
                        if (JoinGeometryUtils.IsCuttingElementInJoin(doc, a, b) != cut) JoinGeometryUtils.SwitchJoinOrder(doc, a, b);
                        ok.Add(id);
                    }
                    catch (Exception ex) when (!(ex is RpcException)) { no.Add(new Dictionary<string, object> { ["id"] = id, ["reason"] = ex.Message.Split('\n')[0] }); }
                }
                if (ok.Count == 0) throw new RpcException(400, "No se unio ningun elemento (deben tocarse o cruzarse).");
                return new Dictionary<string, object> { ["joined"] = ok, ["skipped"] = no };
            });
        }

        // ---------------------------------------------------------------- textos
        /// <summary>Hasta donde se dibujan las lineas de nivel en un corte o alzado (solo en esa vista) y en que lado llevan simbolo.</summary>
        private static object SetLevelExtents(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.ViewType != ViewType.Section && view.ViewType != ViewType.Elevation) throw new RpcException(400, "Los niveles solo se dibujan en cortes y alzados.");
            var right = view.RightDirection; bool alongX = Math.Abs(right.X) > .999; if (!alongX && Math.Abs(right.Y) < .999) throw new RpcException(400, "Solo vistas paralelas a los ejes X o Y.");
            double a = GetNumber(p, "from_m") / FtToM, b = GetNumber(p, "to_m") / FtToM; if (Math.Abs(a - b) < .05 / FtToM) throw new RpcException(400, "'from_m' y 'to_m' estan demasiado juntos.");
            string side = p.TryGetProperty("symbol", out var sv) && sv.ValueKind == JsonValueKind.String ? sv.GetString() : null;
            var only = p.TryGetProperty("level_ids", out _) ? new HashSet<long>(GetIds(p, "level_ids", 100)) : null;
            return InTransaction(doc, "Claude MCP: set_level_extents", () =>
            {
                var res = new List<object>();
                foreach (var lv in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Level)).Cast<Level>())
                {
                    if (only != null && !only.Contains(lv.Id.Value)) continue;
                    var cv = lv.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault() as Line; if (cv == null) continue;
                    XYZ At(double v) { var q = cv.GetEndPoint(0); return alongX ? new XYZ(v, q.Y, q.Z) : new XYZ(q.X, v, q.Z); }
                    bool fwd = (cv.GetEndPoint(1) - cv.GetEndPoint(0)).DotProduct(right) > 0, ab = (At(b) - At(a)).DotProduct(right) > 0;
                    lv.SetCurveInView(DatumExtentType.ViewSpecific, view, fwd == ab ? Line.CreateBound(At(a), At(b)) : Line.CreateBound(At(b), At(a)));
                    if (side != null)
                    {
                        DatumEnds rEnd = fwd ? DatumEnds.End1 : DatumEnds.End0, lEnd = fwd ? DatumEnds.End0 : DatumEnds.End1;
                        void Bubble(DatumEnds e, bool on) { if (on) lv.ShowBubbleInView(e, view); else lv.HideBubbleInView(e, view); }
                        Bubble(rEnd, side == "right" || side == "both"); Bubble(lEnd, side == "left" || side == "both");
                    }
                    res.Add(new Dictionary<string, object> { ["id"] = lv.Id.Value, ["name"] = lv.Name });
                }
                if (res.Count == 0) throw new RpcException(400, "En esa vista no se ve ningun nivel.");
                return new Dictionary<string, object> { ["levels"] = res };
            });
        }

        /// <summary>Guarda en un .rfa nuevo una familia ya cargada en el proyecto; no cambia el proyecto.</summary>
        private static object ExtractFamily(Document doc, JsonElement p)
        {
            string name = GetString(p, "family"), path = RequirePath(p, "path", ".rfa");
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; usa otra.");
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new RpcException(400, "No existe la carpeta de 'path'.");
            var fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (fam.Count != 1) throw new RpcException(400, fam.Count == 0 ? "No hay ninguna familia cargada que se llame '" + name + "'." : "Hay varias familias con ese nombre.");
            if (!fam[0].IsEditable) throw new RpcException(400, "Esa familia no se puede editar (es del sistema o in situ).");
            var fd = doc.EditFamily(fam[0]);
            try { fd.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = false }); } finally { fd.Close(false); }
            return new Dictionary<string, object> { ["path"] = path, ["family"] = fam[0].Name, ["category"] = fam[0].FamilyCategory?.Name, ["bytes"] = new FileInfo(path).Length };
        }

        private static object ReplaceText(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            string a = GetString(p, "find"), b = p.TryGetProperty("replace", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString() : throw new RpcException(400, "Falta 'replace'.");
            int expect = (int)OptNum(p, "expected", 1);
            var hit = new FilteredElementCollector(doc, view.Id).OfClass(typeof(TextNote)).Cast<TextNote>().Where(t => t.OwnerViewId == view.Id && t.Text.Contains(a)).ToList();
            if (hit.Count == 0) throw new RpcException(400, "Ninguna nota de esa vista contiene '" + a + "'.");
            if (hit.Count != expect) throw new RpcException(400, hit.Count + " notas contienen ese texto y se esperaban " + expect + ": da un texto mas largo o ajusta 'expected'.");
            return InTransaction(doc, "Claude MCP: replace_text", () =>
            {
                var done = new List<object>();
                foreach (var t in hit)
                {
                    string old = t.Text.TrimEnd('\r', '\n'), now = old.Replace(a, b);
                    if (string.IsNullOrWhiteSpace(now)) throw new RpcException(400, "La nota quedaria vacia; usa delete_elements.");
                    t.Text = now; done.Add(new Dictionary<string, object> { ["id"] = t.Id.Value, ["before"] = old, ["after"] = now });
                }
                return new Dictionary<string, object> { ["count"] = done.Count, ["notes"] = done };
            });
        }

        // ---------------------------------------------------------------- giro de una planta dentro de su recorte
        private static void RotatePlan(Document doc, View view, double deg)
        {
            if (!view.CropBoxActive) { view.CropBoxActive = true; doc.Regenerate(); }
            var rule = new FilterElementIdRule(new ParameterValueProvider(new ElementId(BuiltInParameter.ID_PARAM)), new FilterNumericEquals(), view.Id);
            var crop = new FilteredElementCollector(doc).WherePasses(new ElementParameterFilter(rule)).ToElementIds().FirstOrDefault(i => i != view.Id);
            if (crop == null || crop == ElementId.InvalidElementId) throw new RpcException(400, "No se encontro el recorte de la vista para girarla.");
            var cb = view.CropBox; var c = cb.Transform.OfPoint((cb.Min + cb.Max) / 2);
            double now = Math.Atan2(cb.Transform.BasisX.Y, cb.Transform.BasisX.X) * 180 / Math.PI, turn = -deg - now;   // girar el recorte a la derecha gira el dibujo a la izquierda
            if (Math.Abs(Math.IEEERemainder(turn, 360)) < 1e-6) return;
            ElementTransformUtils.RotateElement(doc, crop, Line.CreateBound(c, c + XYZ.BasisZ), turn * Math.PI / 180);
            doc.Regenerate();
        }
    }
}
