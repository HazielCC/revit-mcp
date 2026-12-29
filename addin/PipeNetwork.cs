// RevitMcp: redes de tuberia completas. create_pipe_network (tramos -> tubos + codos, T, cruces y reducciones en una sola
// operacion) y configure_pipe_system (tipo de sistema con color, abreviatura y tipo de linea para que se lea en planta).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.UI;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static XYZ Point3(JsonElement q, double z0, string what)
        {
            if (q.ValueKind != JsonValueKind.Array || q.GetArrayLength() != 3 || q.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number)) throw new RpcException(400, what + " debe ser [x, y, altura] en metros.");
            var a = q.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            if (a.Any(v => Math.Abs(v) > 10000)) throw new RpcException(400, what + ": punto fuera de rango.");
            return new XYZ(a[0] / FtToM, a[1] / FtToM, a[2] / FtToM + z0);
        }

        /// <summary>Tres tubos en un punto: si dos siguen derecho y el tercero entra inclinado (30 a 89 grados), dice cual es cual. Revit solo une ramales a 90; un ramal vertical sobre un tubo al 2 % ya es de 88.9.</summary>
        private static (int up, int down, int br, int angle)? WyeAt(List<XYZ> d)
        {
            for (int i = 0; i < 3; i++) for (int j = 0; j < 3; j++)
            {
                if (i == j || d[i].DotProduct(d[j]) > -.9995) continue; int k = 3 - i - j; double g = d[i].AngleTo(d[k]) * 180 / Math.PI;
                if (g >= 29.5 && g <= 89.2) return (i, j, k, (int)Math.Round(g));
            }
            return null;
        }

        private sealed class NetSeg { public int Index; public XYZ A, B; public double Dia; public PipeType Type; public ElementId Sys; public Pipe Pipe; }

        // ------------------------------------------------------------------ Y a 45: la API no une ramales oblicuos (NewTeeFitting exige ~90)
        private static string WyeName(double dMain, double dBranch, int angle) => (angle > 75 ? "T " : "Y ") + angle + " " + Math.Round(dMain * 304.8) + "x" + Math.Round(dBranch * 304.8);

        private static object CreatePipeWyeFamily(UIApplication app, JsonElement p)
        {
            var folder = GetString(p, "folder"); if (!System.IO.Path.IsPathRooted(folder) || !System.IO.Directory.Exists(folder)) throw new RpcException(400, "No existe la carpeta: " + folder);
            double mm1 = OptNum(p, "main_diameter_mm", 0), mm2 = OptNum(p, "branch_diameter_mm", 0); int angle = (int)Math.Round(OptNum(p, "angle_deg", 45));
            if (mm1 < 10 || mm1 > 1000 || mm2 < 10 || mm2 > mm1) throw new RpcException(400, "main_diameter_mm: 10 a 1000; branch_diameter_mm: de 10 al del principal.");
            if (angle < 30 || angle > 89) throw new RpcException(400, "angle_deg: 30 a 89 (para 90 Revit ya tiene la T).");
            double dMain = mm1 / 304.8, dBranch = mm2 / 304.8; string name = WyeName(dMain, dBranch, angle), file = System.IO.Path.Combine(folder, name + ".rfa");
            if (System.IO.File.Exists(file)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + file);
            string tpl = FindFamilyTemplate(app, "Metric Generic Model") ?? throw new RpcException(400, "No se encontro la plantilla 'Metric Generic Model'.");
            var fam = app.Application.NewFamilyDocument(tpl); int nc = 0;
            try
            {
                using (var t = new Transaction(fam, "Y"))
                {
                    t.Start();
                    fam.OwnerFamily.FamilyCategory = Category.GetCategory(fam, BuiltInCategory.OST_PipeFitting);
                    foreach (var (bp, val) in new[] { (BuiltInParameter.FAMILY_ALWAYS_VERTICAL, 0), (BuiltInParameter.FAMILY_WORK_PLANE_BASED, 1) }) { var fp = fam.OwnerFamily.get_Parameter(bp); if (fp != null && !fp.IsReadOnly) fp.Set(val); }
                    double rad = angle * Math.PI / 180, wall = 4 / 304.8, half = angle > 75 ? dBranch * .5 + 30 / 304.8 : dMain * .75 + 20 / 304.8, back = angle > 75 ? half : half + dBranch * .5, reach = (dMain / 2 + dBranch / 2 * Math.Cos(rad)) / Math.Sin(rad) + 40 / 304.8;
                    Extrusion Tube(XYZ from, XYZ dirn, double len, double dia)
                    {
                        var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(dirn, from)); var pl = sp.GetPlane(); double r = dia / 2 + wall;
                        var lp = new CurveArray(); lp.Append(Arc.Create(from, r, 0, Math.PI, pl.XVec, pl.YVec)); lp.Append(Arc.Create(from, r, Math.PI, 2 * Math.PI, pl.XVec, pl.YVec));
                        var ar = new CurveArrArray(); ar.Append(lp); return fam.FamilyCreate.NewExtrusion(true, ar, sp, len);
                    }
                    // origen = cruce de ejes; +X = aguas arriba del tubo principal; el ramal sale en el plano XY
                    var bd = new XYZ(Math.Cos(rad), Math.Sin(rad), 0);
                    var main = Tube(new XYZ(-half, 0, 0), XYZ.BasisX, half + back, dMain); var br = Tube(XYZ.Zero, bd, reach, dBranch);
                    fam.Regenerate();
                    void Conn(Extrusion ex, XYZ n, double dia)
                    {
                        var f = Faces(ex).OfType<PlanarFace>().OrderByDescending(q => q.FaceNormal.DotProduct(n)).First();
                        var c = ConnectorElement.CreatePipeConnector(fam, PipeSystemType.Fitting, f.Reference); fam.Regenerate();
                        if (!SetIfWritable(c, BuiltInParameter.CONNECTOR_DIAMETER, dia)) SetIfWritable(c, BuiltInParameter.CONNECTOR_RADIUS, dia / 2);
                    }
                    Conn(main, XYZ.BasisX, dMain); Conn(main, -XYZ.BasisX, dMain); Conn(br, bd, dBranch);
                    if (t.Commit() != TransactionStatus.Committed) throw new RpcException(500, "Revit no acepto la geometria de la Y.");
                }
                nc = new FilteredElementCollector(fam).OfClass(typeof(ConnectorElement)).GetElementCount(); if (nc != 3) throw new RpcException(500, "La Y quedo con " + nc + " conectores.");
                fam.SaveAs(file);
            }
            finally { try { fam.Close(false); } catch { } }
            return new Dictionary<string, object> { ["path"] = file, ["name"] = name, ["connectors"] = nc, ["note"] = "Cargala con load_family; create_pipe_network la usa sola donde un ramal entra a " + angle + " grados." };
        }

        /// <summary>Coloca la Y en el cruce, la orienta, recorta los tres tubos a sus bocas y los conecta.</summary>
        private static FamilyInstance PlaceWye(Document doc, Level level, FamilySymbol sym, XYZ node, XYZ up, XYZ branch, Pipe pUp, Pipe pDown, Pipe pBranch)
        {
            if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
            // sobre un plano propio: una familia basada en nivel no admite la inclinacion de la pendiente ni quedar "boca abajo"
            XYZ z = up.CrossProduct(branch).Normalize();
            FamilyInstance fi = null; var why = new List<string>();
            string V(XYZ q) => "(" + Math.Round(q.X, 4) + ", " + Math.Round(q.Y, 4) + ", " + Math.Round(q.Z, 4) + ")";
            for (int mode = 0; mode < 3 && fi == null; mode++)
            {
                using (var st = new SubTransaction(doc))
                {
                    st.Start();
                    try
                    {
                        var sp = SketchPlane.Create(doc, mode == 2 ? Plane.CreateByOriginAndBasis(node, up, z.CrossProduct(up)) : Plane.CreateByNormalAndOrigin(z, node)); doc.Regenerate();
                        var got = mode == 1 ? doc.Create.NewFamilyInstance(node, sym, up, sp, Autodesk.Revit.DB.Structure.StructuralType.NonStructural) : doc.Create.NewFamilyInstance(sp.GetPlaneReference(), node, up, sym);
                        doc.Regenerate(); var tr = got.GetTotalTransform();
                        if (tr.Origin.DistanceTo(node) > 1 / 304.8 || tr.BasisX.DotProduct(up) < .99999 || tr.BasisZ.DotProduct(z) < .99999) throw new RpcException(400, "quedo en " + V(tr.Origin - node) + " X" + V(tr.BasisX) + " Z" + V(tr.BasisZ) + "; se pidio X" + V(up) + " Z" + V(z));
                        st.Commit(); fi = got;
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { if (st.GetStatus() == TransactionStatus.Started) st.RollBack(); why.Add(mode + ": " + ex.Message.Trim()); }
                }
            }
            if (fi == null) throw new RpcException(400, "Revit no dejo orientar la pieza. " + string.Join(" | ", why));
            foreach (var q in new[] { (pUp, up), (pDown, -up), (pBranch, branch) })
            {
                var c = ConnectorList(fi).OrderByDescending(k => k.CoordinateSystem.BasisZ.DotProduct(q.Item2)).First();
                var lc = (LocationCurve)q.Item1.Location; XYZ a = lc.Curve.GetEndPoint(0), b = lc.Curve.GetEndPoint(1); bool first = a.DistanceTo(node) < b.DistanceTo(node); var far = first ? b : a;
                if ((far - c.Origin).DotProduct(q.Item2) < 10 / 304.8) throw new RpcException(400, "el tubo es mas corto que la pieza.");
                lc.Curve = first ? Line.CreateBound(c.Origin, far) : Line.CreateBound(far, c.Origin); doc.Regenerate();
                ConnectorList(q.Item1).OrderBy(k => k.Origin.DistanceTo(c.Origin)).First().ConnectTo(c);
            }
            return fi;
        }

        private static object CreatePipeNetwork(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            if (!p.TryGetProperty("segments", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0 || arr.GetArrayLength() > 300) throw new RpcException(400, "'segments': 1 a 300 tramos.");
            double tol = OptNum(p, "tolerance_mm", 2) / 304.8; bool open = p.TryGetProperty("allow_unjoined", out var au) && au.ValueKind == JsonValueKind.True;
            if (tol < .1 / 304.8 || tol > 50 / 304.8) throw new RpcException(400, "tolerance_mm: 0.1 a 50.");
            var ptypes = new Dictionary<string, PipeType>(); var systems = new Dictionary<string, ElementId>();
            PipeType TypeOf(string n) => ptypes.TryGetValue(n ?? "", out var t) ? t : ptypes[n ?? ""] = n != null ? FindNamed<PipeType>(doc, n, "el tipo de tuberia")
                : new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().OrderBy(x => x.Name).FirstOrDefault() ?? throw new RpcException(400, "El proyecto no tiene tipos de tuberia (usa una plantilla de plomeria).");
            ElementId SysOf(string n) => systems.TryGetValue(n ?? "", out var t) ? t : systems[n ?? ""] = n != null ? FindNamed<PipingSystemType>(doc, n, "el sistema").Id
                : (new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>().OrderBy(x => x.SystemClassification == MEPSystemClassification.Sanitary ? 0 : 1).FirstOrDefault() ?? throw new RpcException(400, "No hay tipos de sistema de tuberia.")).Id;

            var segs = new List<NetSeg>(); int n0 = 0; double shortest = Math.Max(doc.Application.ShortCurveTolerance, .02 / FtToM);
            foreach (var s in arr.EnumerateArray())
            {
                string w = "segments[" + n0 + "]";
                if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("start", out var sa) || !s.TryGetProperty("end", out var sb)) throw new RpcException(400, w + " necesita 'start' y 'end'.");
                double d = OptNum(s, "diameter_mm", 0); if (d < 5 || d > 2000) throw new RpcException(400, w + ".diameter_mm: 5 a 2000.");
                var g = new NetSeg { Index = n0, A = Point3(sa, level.Elevation, w + ".start"), B = Point3(sb, level.Elevation, w + ".end"), Dia = d / 304.8, Type = TypeOf(OptStr(s, "pipe_type") ?? OptStr(p, "pipe_type")), Sys = SysOf(OptStr(s, "system_type") ?? OptStr(p, "system_type")) };
                if (g.A.DistanceTo(g.B) < shortest) throw new RpcException(400, w + " es demasiado corto."); segs.Add(g); n0++;
            }
            var ends = new List<XYZ>(); void AddNode(XYZ q) { if (!ends.Any(e => e.DistanceTo(q) <= tol)) ends.Add(q); }
            foreach (var s in segs) { AddNode(s.A); AddNode(s.B); }
            XYZ Snap(XYZ q) => ends.First(e => e.DistanceTo(q) <= tol);
            // un extremo que cae a medio tramo parte ese tramo: asi salen las T sin tener que cortarlas a mano
            var parts = new List<NetSeg>();
            foreach (var s in segs)
            {
                XYZ a = Snap(s.A), b = Snap(s.B); var dir = (b - a).Normalize(); double len = a.DistanceTo(b);
                var cuts = ends.Select(e => new { e, t = (e - a).DotProduct(dir) }).Where(q => q.t > tol && q.t < len - tol && (a + dir * q.t).DistanceTo(q.e) <= tol).OrderBy(q => q.t).Select(q => q.e).ToList();
                cuts.Insert(0, a); cuts.Add(b);
                for (int i = 0; i + 1 < cuts.Count; i++) parts.Add(new NetSeg { Index = s.Index, A = cuts[i], B = cuts[i + 1], Dia = s.Dia, Type = s.Type, Sys = s.Sys });
            }
            var extra = new List<Element>();
            if (p.TryGetProperty("connect_elements", out var ce) && ce.ValueKind == JsonValueKind.Array) foreach (var q in ce.EnumerateArray()) extra.Add(GetElement(doc, q.GetInt64()));

            FamilySymbol WyeSymbol(double d1, double d2, int ang)
            {
                string nm = WyeName(d1, d2, ang);
                return new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).OfCategory(BuiltInCategory.OST_PipeFitting).Cast<FamilySymbol>().FirstOrDefault(q => q.FamilyName == nm)
                    ?? throw new RpcException(400, "falta la pieza '" + nm + "': creala con create_pipe_wye_family (main_diameter_mm " + Math.Round(d1 * 304.8) + ", branch_diameter_mm " + Math.Round(d2 * 304.8) + ", angle_deg " + ang + ") y cargala con load_family.");
            }

            var before = new HashSet<ElementId>(new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeFitting).WhereElementIsNotElementType().ToElementIds());
            return InTransaction(doc, "Claude MCP: create_pipe_network", () =>
            {
                foreach (var s in parts)
                {
                    s.Pipe = Pipe.Create(doc, s.Sys, s.Type.Id, level.Id, s.A, s.B);
                    var dp = s.Pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM); dp.Set(s.Dia);
                    if (Math.Abs(dp.AsDouble() - s.Dia) * 304.8 > 6) throw new RpcException(400, "segments[" + s.Index + "]: el tipo '" + s.Type.Name + "' no tiene el diametro " + Math.Round(s.Dia * 304.8) + " mm (Revit puso " + Math.Round(dp.AsDouble() * 304.8, 1) + ").");
                }
                doc.Regenerate();
                var fittings = new List<object>(); var bad = new List<object>(); var free = new List<object>(); int joined = 0;
                object NodePt(XYZ q) => new[] { Math.Round(q.X * FtToM, 3), Math.Round(q.Y * FtToM, 3), Math.Round((q.Z - level.Elevation) * FtToM, 3) };
                foreach (var node in ends.OrderByDescending(e => parts.Count(s => s.A.IsAlmostEqualTo(e) || s.B.IsAlmostEqualTo(e))))
                {
                    var at = parts.Where(s => s.A.IsAlmostEqualTo(node) || s.B.IsAlmostEqualTo(node)).ToList();
                    // el conector se busca por el lado del tubo, no por distancia: al colocar un accesorio vecino el tubo ya se recorto
                    var cs = at.Select(s => { var away = (s.A.IsAlmostEqualTo(node) ? s.B - s.A : s.A - s.B).Normalize(); return ConnectorList(s.Pipe).OrderBy(c => c.CoordinateSystem.BasisZ.DotProduct(away)).First(); }).ToList();
                    var dirs = at.Select(s => (s.A.IsAlmostEqualTo(node) ? s.B - s.A : s.A - s.B).Normalize()).ToList();
                    if (cs.Count == 1)
                    {
                        var hit = extra.SelectMany(ConnectorList).FirstOrDefault(c => !c.IsConnected && c.Domain == Domain.DomainPiping && c.Origin.DistanceTo(cs[0].Origin) <= Math.Max(tol, 5 / 304.8));
                        if (hit != null) { cs[0].ConnectTo(hit); joined++; } else free.Add(NodePt(node));
                        continue;
                    }
                    using (var st = new SubTransaction(doc))
                    {
                        st.Start(); string kind = "?";
                        try
                        {
                            FamilyInstance fi = null; int i0 = -1, j0 = -1;
                            for (int i = 0; i < cs.Count && i0 < 0; i++) for (int j = i + 1; j < cs.Count; j++) if (dirs[i].DotProduct(dirs[j]) < -.9995) { i0 = i; j0 = j; break; }
                            if (cs.Count == 2)
                            {
                                bool same = Math.Abs(at[0].Dia - at[1].Dia) < 1e-6;
                                if (i0 < 0) { kind = "codo"; fi = doc.Create.NewElbowFitting(cs[0], cs[1]); }
                                else if (same) { kind = "directa"; cs[0].ConnectTo(cs[1]); }
                                else { kind = "reduccion"; fi = doc.Create.NewTransitionFitting(cs[0], cs[1]); }
                            }
                            else if (cs.Count == 3)
                            {
                                kind = "T"; if (i0 < 0) throw new RpcException(400, "ninguno de los tres tubos sigue derecho a otro; para una T dos deben estar alineados.");
                                var w = WyeAt(dirs);
                                if (w != null)
                                {
                                    kind = w.Value.angle > 75 ? "T inclinada" : "Y"; if (Math.Abs(at[w.Value.up].Dia - at[w.Value.down].Dia) > 1e-6) throw new RpcException(400, "en un ramal inclinado el tubo principal debe tener el mismo diametro a ambos lados.");
                                    var sym = WyeSymbol(at[w.Value.up].Dia, at[w.Value.br].Dia, w.Value.angle);
                                    fi = PlaceWye(doc, level, sym, node, dirs[w.Value.up], dirs[w.Value.br], at[w.Value.up].Pipe, at[w.Value.down].Pipe, at[w.Value.br].Pipe);
                                }
                                int k = 3 - i0 - j0; fi = fi ?? doc.Create.NewTeeFitting(cs[i0], cs[j0], cs[k]);
                            }
                            else if (cs.Count == 4)
                            {
                                kind = "cruz"; var rest = Enumerable.Range(0, 4).Where(q => q != i0 && q != j0).ToList();
                                if (i0 < 0 || dirs[rest[0]].DotProduct(dirs[rest[1]]) > -.9995) throw new RpcException(400, "cuatro tubos solo se unen si forman una cruz.");
                                fi = doc.Create.NewCrossFitting(cs[i0], cs[j0], cs[rest[0]], cs[rest[1]]);
                            }
                            else throw new RpcException(400, cs.Count + " tubos en un punto.");
                            doc.Regenerate(); st.Commit(); joined++;
                            if (fi != null) fittings.Add(new Dictionary<string, object> { ["id"] = fi.Id.Value, ["kind"] = kind, ["family"] = fi.Symbol.FamilyName, ["at"] = NodePt(node) });
                        }
                        catch (Exception ex) when (!(ex is OutOfMemoryException))
                        {
                            if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                            bad.Add(new Dictionary<string, object> { ["at"] = NodePt(node), ["kind"] = kind, ["segments"] = at.Select(s => s.Index).ToList(), ["diameters_mm"] = at.Select(s => Math.Round(s.Dia * 304.8)).ToList(), ["reason"] = ex.Message.Trim() });
                        }
                    }
                }
                if (bad.Count > 0 && !open) throw new RpcException(400, "No se pudieron unir " + bad.Count + " puntos; no se creo nada. " + JsonSerializer.Serialize(bad.Take(6)) + " Ajusta el trazo o usa allow_unjoined.");
                doc.Regenerate();
                // Revit agrega por su cuenta reducciones junto a codos y T cuando cambian los diametros: tambien se informan
                foreach (var e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_PipeFitting).WhereElementIsNotElementType().OfType<FamilyInstance>().Where(q => !before.Contains(q.Id)))
                {
                    if (fittings.Cast<Dictionary<string, object>>().Any(f => (long)f["id"] == e.Id.Value)) continue;
                    var cx = ConnectorList(e); var mid = cx.Count > 0 ? cx.Aggregate(XYZ.Zero, (z, c) => z + c.Origin) / cx.Count : ((LocationPoint)e.Location).Point;
                    fittings.Add(new Dictionary<string, object> { ["id"] = e.Id.Value, ["kind"] = "reduccion automatica", ["family"] = e.Symbol.FamilyName, ["at"] = NodePt(mid) });
                }
                double Len(Pipe q) => q.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH).AsDouble() * FtToM;
                var res = new Dictionary<string, object>
                {
                    ["id"] = parts[0].Pipe.Id.Value,
                    ["pipes"] = parts.Select(s => new Dictionary<string, object> { ["segment"] = s.Index, ["id"] = s.Pipe.Id.Value, ["length_m"] = Math.Round(Len(s.Pipe), 3) }).ToList(),
                    ["fittings"] = fittings, ["joined"] = joined, ["open_ends"] = free,
                };
                if (bad.Count > 0) res["unjoined"] = bad;
                return res;
            });
        }

        private static Color ColorArg(JsonElement p)
        {
            if (!p.TryGetProperty("color", out var c)) return null;
            if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() != 3 || c.EnumerateArray().Any(q => q.ValueKind != JsonValueKind.Number || !q.TryGetInt32(out var v) || v < 0 || v > 255)) throw new RpcException(400, "color: [r, g, b] de 0 a 255.");
            var v3 = c.EnumerateArray().Select(q => (byte)q.GetInt32()).ToArray(); return new Color(v3[0], v3[1], v3[2]);
        }

        private static ElementId LinePatternArg(Document doc, string pat)
        {
            if (pat == null) return null; if (pat.Equals("solid", StringComparison.OrdinalIgnoreCase)) return LinePatternElement.GetSolidPatternId();
            var all = new FilteredElementCollector(doc).OfClass(typeof(LinePatternElement)).Cast<LinePatternElement>().ToList();
            return (all.FirstOrDefault(q => q.Name.Equals(pat, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(q => q.Name.IndexOf(pat, StringComparison.OrdinalIgnoreCase) >= 0))?.Id
                ?? throw new RpcException(400, "No existe el tipo de linea '" + pat + "'. Disponibles: solid, " + string.Join(", ", all.Select(q => q.Name).OrderBy(q => q).Take(40)));
        }

        /// <summary>Color, grosor y tipo de linea de elementos concretos en UNA vista (no cambia el modelo).</summary>
        private static object SetElementsGraphics(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.IsTemplate || !view.AreGraphicsOverridesAllowed()) throw new RpcException(400, "Esa vista no admite cambios graficos por elemento.");
            if (!p.TryGetProperty("element_ids", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0 || arr.GetArrayLength() > 2000) throw new RpcException(400, "element_ids: 1 a 2000.");
            var ids = arr.EnumerateArray().Select(q => GetElement(doc, q.GetInt64()).Id).ToList();
            bool B(string k) => p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
            var col = ColorArg(p); var pat = LinePatternArg(doc, OptStr(p, "line_pattern")); int w = (int)OptNum(p, "line_weight", 0); if (w < 0 || w > 16) throw new RpcException(400, "line_weight: 1 a 16.");
            Color fill = null; ElementId solid = null;
            if (p.TryGetProperty("cut_fill", out var cf) && cf.ValueKind == JsonValueKind.Array && cf.GetArrayLength() == 3)
            {
                var k = cf.EnumerateArray().Select(q => (byte)Math.Clamp(q.GetInt32(), 0, 255)).ToArray(); fill = new Color(k[0], k[1], k[2]);
                solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(q => q.GetFillPattern().IsSolidFill)?.Id ?? throw new RpcException(400, "El proyecto no tiene patron de relleno solido.");
            }
            if (!B("reset") && col == null && pat == null && w == 0 && fill == null && !p.TryGetProperty("halftone", out _)) throw new RpcException(400, "Indica color, line_weight, line_pattern, cut_fill, halftone o reset.");
            return InTransaction(doc, "Claude MCP: set_elements_graphics", () =>
            {
                foreach (var id in ids)
                {
                    var o = B("reset") ? new OverrideGraphicSettings() : view.GetElementOverrides(id);
                    if (col != null) { o.SetProjectionLineColor(col); o.SetCutLineColor(col); }
                    if (w > 0) { o.SetProjectionLineWeight(w); o.SetCutLineWeight(w); }
                    if (pat != null) { o.SetProjectionLinePatternId(pat); o.SetCutLinePatternId(pat); }
                    if (fill != null) { o.SetCutForegroundPatternId(solid); o.SetCutForegroundPatternColor(fill); o.SetCutForegroundPatternVisible(true); }
                    if (p.TryGetProperty("halftone", out _)) o.SetHalftone(B("halftone"));
                    view.SetElementOverrides(id, o);
                }
                return new Dictionary<string, object> { ["view_id"] = view.Id.Value, ["count"] = ids.Count };
            });
        }

        private static object ConfigurePipeSystem(Document doc, JsonElement p)
        {
            string name = GetString(p, "name"), cls = OptStr(p, "classification"), abbr = OptStr(p, "abbreviation"), pat = OptStr(p, "line_pattern");
            if (name.IndexOfAny("\\:{}[]|;<>?`~".ToCharArray()) >= 0) throw new RpcException(400, "name tiene caracteres que Revit no admite.");
            var st = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>().FirstOrDefault(q => string.Equals(q.Name, name, StringComparison.OrdinalIgnoreCase));
            var map = new Dictionary<string, MEPSystemClassification>
            {
                ["cold_water"] = MEPSystemClassification.DomesticColdWater, ["hot_water"] = MEPSystemClassification.DomesticHotWater, ["sanitary"] = MEPSystemClassification.Sanitary, ["vent"] = MEPSystemClassification.Vent, ["other"] = MEPSystemClassification.OtherPipe,
            };
            if (st == null && (cls == null || !map.ContainsKey(cls))) throw new RpcException(400, "No existe el sistema '" + name + "'; para crearlo indica classification: " + string.Join(", ", map.Keys) + ".");
            if (st != null && cls != null && map.TryGetValue(cls, out var want) && st.SystemClassification != want) throw new RpcException(400, "'" + name + "' ya existe con otra clasificacion (" + st.SystemClassification + ").");
            var col = ColorArg(p); var patId = LinePatternArg(doc, pat);
            int w = (int)OptNum(p, "line_weight", 0); if (w < 0 || w > 16) throw new RpcException(400, "line_weight: 1 a 16.");
            return InTransaction(doc, "Claude MCP: configure_pipe_system", () =>
            {
                bool isNew = st == null; if (isNew) st = PipingSystemType.Create(doc, map[cls], name);
                if (abbr != null) st.Abbreviation = abbr; if (col != null) st.LineColor = col; if (w > 0) st.LineWeight = w; if (patId != null) st.LinePatternId = patId;
                if (p.TryGetProperty("calculate_flow", out var cf)) st.CalculationLevel = cf.ValueKind == JsonValueKind.True ? Autodesk.Revit.DB.Mechanical.SystemCalculationLevel.All : Autodesk.Revit.DB.Mechanical.SystemCalculationLevel.None;
                return new Dictionary<string, object> { ["id"] = st.Id.Value, ["name"] = st.Name, ["classification"] = st.SystemClassification.ToString(), ["created"] = isNew, ["abbreviation"] = st.Abbreviation };
            });
        }
    }
}
