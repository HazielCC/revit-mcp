// RevitMcp: modelado y edicion (punto 3): move/copy/rotate_elements, create_column, create_roof, create_stairs, import_cad.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static ICollection<ElementId> ElementIdsArg(Document doc, JsonElement p, int max)
        {
            var ids = GetIds(p, "element_ids", max);
            foreach (var id in ids) GetElement(doc, id);
            return ids.Select(i => new ElementId(i)).ToList();
        }

        private static XYZ VectorArg(JsonElement p)
        {
            double dx = OptNum(p, "dx_m", 0), dy = OptNum(p, "dy_m", 0), dz = OptNum(p, "dz_m", 0);
            if (Math.Abs(dx) > 1000 || Math.Abs(dy) > 1000 || Math.Abs(dz) > 1000) throw new RpcException(400, "Desplazamiento fuera de rango (max 1000 m).");
            if (dx == 0 && dy == 0 && dz == 0) throw new RpcException(400, "Indica dx_m, dy_m o dz_m.");
            return new XYZ(dx / FtToM, dy / FtToM, dz / FtToM);
        }

        private static object MoveElements(Document doc, JsonElement p)
        {
            var ids = ElementIdsArg(doc, p, 500); var v = VectorArg(p);
            return InTransaction(doc, "Claude MCP: move_elements", () =>
            {
                ElementTransformUtils.MoveElements(doc, ids, v);
                return new Dictionary<string, object> { ["moved"] = ids.Count, ["vector_m"] = new[] { v.X * FtToM, v.Y * FtToM, v.Z * FtToM } };
            });
        }

        private static object CopyElements(Document doc, JsonElement p)
        {
            var ids = ElementIdsArg(doc, p, 200); var v = VectorArg(p);
            return InTransaction(doc, "Claude MCP: copy_elements", () =>
            {
                var created = ElementTransformUtils.CopyElements(doc, ids, v);
                return new Dictionary<string, object> { ["copied"] = ids.Count, ["new_ids"] = created.Select(i => i.Value).Take(500).ToList() };
            });
        }

        private static object RotateElements(Document doc, JsonElement p)
        {
            var ids = ElementIdsArg(doc, p, 500); var c = GetPoint(p, "center", 0);
            double deg = OptNum(p, "angle_deg", 0);
            if (deg == 0 || Math.Abs(deg) > 360) throw new RpcException(400, "angle_deg debe ser distinto de 0 y de -360 a 360.");
            return InTransaction(doc, "Claude MCP: rotate_elements", () =>
            {
                int unjoined = 0;
                foreach (var id in ids)   // un muro unido a otros no puede girar: se sueltan sus extremos
                    if (doc.GetElement(id) is Wall w) { WallUtils.DisallowWallJoinAtEnd(w, 0); WallUtils.DisallowWallJoinAtEnd(w, 1); unjoined++; }
                ElementTransformUtils.RotateElements(doc, ids, Line.CreateBound(c, c + XYZ.BasisZ), deg * Math.PI / 180.0);
                var res = new Dictionary<string, object> { ["rotated"] = ids.Count, ["angle_deg"] = deg };
                if (unjoined > 0) res["note"] = unjoined + " muro(s) quedaron sin union en sus extremos; reubicalos con modify_wall si deben volver a encontrarse con otros.";
                return res;
            });
        }

        private static object CreateColumn(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            var pt = GetPoint(p, "point", level.Elevation);
            FamilySymbol sym;
            if (p.TryGetProperty("type_id", out _)) sym = GetElement(doc, GetLong(p, "type_id")) as FamilySymbol ?? throw new RpcException(400, "type_id no es un tipo de familia.");
            else sym = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                    .FirstOrDefault(s => s.Category != null && (s.Category.Id.Value == (long)BuiltInCategory.OST_StructuralColumns || s.Category.Id.Value == (long)BuiltInCategory.OST_Columns))
                    ?? throw new RpcException(400, "El proyecto no tiene familias de columna: carga una con load_family (ver list_families) y vuelve a intentarlo.");
            Level top = p.TryGetProperty("top_level_id", out _) ? (GetElement(doc, GetLong(p, "top_level_id")) as Level ?? throw new RpcException(400, "top_level_id no es un nivel.")) : null;
            return InTransaction(doc, "Claude MCP: create_column", () =>
            {
                if (!sym.IsActive) sym.Activate();
                var fi = doc.Create.NewFamilyInstance(pt, sym, level, StructuralType.Column);
                if (top != null)
                {
                    var tp = fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);
                    if (tp != null && !tp.IsReadOnly) tp.Set(top.Id);
                    var to = fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
                    if (to != null && !to.IsReadOnly) to.Set(0.0);
                }
                // Este overload toma la Z del punto como desfase sobre el nivel: sin esto la columna de un nivel alto queda al doble de altura.
                var bo = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                if (bo != null && !bo.IsReadOnly) bo.Set(0.0);
                return new Dictionary<string, object> { ["id"] = fi.Id.Value, ["type"] = sym.Name, ["level"] = level.Name };
            });
        }

        private static object CreateRoof(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            if (!p.TryGetProperty("boundary", out var b) || b.ValueKind != JsonValueKind.Array || b.GetArrayLength() < 3 || b.GetArrayLength() > 200)
                throw new RpcException(400, "'boundary' debe ser una lista de 3 a 200 puntos [x, y] en metros.");
            var pts = new List<XYZ>();
            foreach (var e in b.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2 || e[0].ValueKind != JsonValueKind.Number || e[1].ValueKind != JsonValueKind.Number)
                    throw new RpcException(400, "Cada punto de 'boundary' es [x, y].");
                pts.Add(new XYZ(e[0].GetDouble() / FtToM, e[1].GetDouble() / FtToM, level.Elevation));
            }
            RoofType rt = OptStr(p, "roof_type") != null ? FindNamed<RoofType>(doc, OptStr(p, "roof_type"), "el tipo de cubierta")
                : new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().Where(r => r.GetCompoundStructure() != null).OrderBy(r => r.Name).FirstOrDefault() ?? throw new RpcException(400, "No hay tipos de cubierta basicos (roof_type).");
            double slope = OptNum(p, "slope_percent", 0);
            if (slope < 0 || slope > 300) throw new RpcException(400, "slope_percent: 0 a 300.");
            HashSet<int> slopedEdges = null;
            if (p.TryGetProperty("sloped_edges", out var se) && se.ValueKind == JsonValueKind.Array)
            {
                slopedEdges = new HashSet<int>();
                foreach (var e in se.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var ei) || ei < 0 || ei >= pts.Count)
                        throw new RpcException(400, "sloped_edges: indices de lados entre 0 y " + (pts.Count - 1) + " (el lado i va del punto i al i+1 de 'boundary').");
                    slopedEdges.Add(ei);
                }
                if (slopedEdges.Count == 0) throw new RpcException(400, "sloped_edges no puede estar vacio (omitelo para inclinar todos los lados).");
                if (slope <= 0) throw new RpcException(400, "sloped_edges necesita slope_percent > 0.");
            }
            double offset = OptNum(p, "offset_m", 0) / FtToM;
            return InTransaction(doc, "Claude MCP: create_roof", () =>
            {
                var arr = new CurveArray();
                for (int i = 0; i < pts.Count; i++)
                {
                    var a = pts[i]; var c = pts[(i + 1) % pts.Count];
                    if (a.DistanceTo(c) < 0.01) throw new RpcException(400, "Dos puntos consecutivos de 'boundary' coinciden.");
                    arr.Append(Line.CreateBound(a, c));
                }
                ModelCurveArray mcs = new ModelCurveArray();
                FootPrintRoof roof;
                try { roof = doc.Create.NewFootPrintRoof(arr, level, rt, out mcs); }
                catch (ArgumentNullException ex) { throw new RpcException(500, "NewFootPrintRoof: " + ex.ParamName + " | " + (ex.StackTrace ?? "").Split('\n').FirstOrDefault()); }
                if (slope > 0)
                {
                    int idx = 0;
                    foreach (ModelCurve mc in mcs)
                    {
                        bool on = slopedEdges == null || slopedEdges.Contains(idx++);
                        roof.set_DefinesSlope(mc, on);
                        if (on) roof.set_SlopeAngle(mc, slope / 100.0);
                    }
                }
                if (offset != 0) roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.Set(offset);
                doc.Regenerate();   // sin esto el area calculada aun puede ser 0
                return new Dictionary<string, object> { ["id"] = roof.Id.Value, ["type"] = rt.Name, ["area_m2"] = Math.Round(roof.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() * FtToM * FtToM ?? 0, 1), ["slope_percent"] = slope };
            });
        }

        private static object CreateStairs(Document doc, JsonElement p)
        {
            var baseL = GetElement(doc, GetLong(p, "base_level_id")) as Level ?? throw new RpcException(400, "base_level_id no es un nivel.");
            var topL = GetElement(doc, GetLong(p, "top_level_id")) as Level ?? throw new RpcException(400, "top_level_id no es un nivel.");
            if (topL.Elevation <= baseL.Elevation + 0.1) throw new RpcException(400, "top_level_id debe estar por encima de base_level_id.");
            var a = GetPoint(p, "start", baseL.Elevation); var b = GetPoint(p, "end", baseL.Elevation);
            if (a.DistanceTo(b) < 0.5) throw new RpcException(400, "El tramo de escalera es demasiado corto.");
            double width = OptNum(p, "width_m", 1.2) / FtToM;
            if (width < 0.5 / FtToM || width > 6 / FtToM) throw new RpcException(400, "width_m: 0.5 a 6.");
            var kind = OptStr(p, "stairs_type") != null ? FindNamed<Autodesk.Revit.DB.Architecture.StairsType>(doc, OptStr(p, "stairs_type"), "el tipo de escalera") : null;
            ElementId stairsId = ElementId.InvalidElementId;
            XYZ endUsed = b;
            using (var scope = new StairsEditScope(doc, "Claude MCP: create_stairs"))
            {
                stairsId = scope.Start(baseL.Id, topL.Id);
                using (var tx = new Transaction(doc, "Claude MCP: create_stairs (tramo)"))
                {
                    tx.Start();
                    var st0 = doc.GetElement(stairsId) as Stairs;
                    if (kind != null) { st0.ChangeTypeId(kind.Id); doc.Regenerate(); }
                    // n contrahuellas (las fija Revit segun la altura) => n-1 huellas: la longitud del tramo debe ser (n-1) x huella,
                    // si no, el extremo superior no coincide con el nivel y Revit avisa.
                    int n = st0.DesiredRisersNumber; double tread = st0.ActualTreadDepth;
                    double userTread = a.DistanceTo(b) / Math.Max(1, n - 1);
                    if (userTread > tread && userTread <= 0.4 / FtToM) { try { st0.ActualTreadDepth = userTread; tread = userTread; } catch { } }
                    var dir = (b - a).Normalize();
                    endUsed = a + dir * (tread * (n - 1));
                    var run = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(a, endUsed), StairsRunJustification.Center);
                    try { run.ActualRunWidth = width; } catch { }
                    tx.Commit();
                }
                scope.Commit(new QuietFailures());
            }
            var st = doc.GetElement(stairsId) as Stairs;
            return new Dictionary<string, object>
            {
                ["id"] = stairsId.Value, ["type"] = doc.GetElement(st?.GetTypeId() ?? ElementId.InvalidElementId)?.Name, ["steps"] = st?.ActualRisersNumber, ["riser_mm"] = st != null ? Math.Round(st.ActualRiserHeight * 304.8, 1) : 0,
                ["tread_mm"] = st != null ? Math.Round(st.ActualTreadDepth * 304.8, 1) : 0, ["end_used"] = new[] { Math.Round(endUsed.X * FtToM, 3), Math.Round(endUsed.Y * FtToM, 3) }, ["railings"] = StairsRails(doc, st),
                ["note"] = "Revit fija las contrahuellas segun la altura entre niveles; el tramo se ajusta a (contrahuellas-1) huellas, por eso 'end_used' puede diferir de 'end' en longitud (misma direccion).",
            };
        }

        private static object ImportCad(Document doc, JsonElement p)
        {
            string path = GetString(p, "path").Trim();
            if (!Path.IsPathRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) throw new RpcException(400, "path debe ser una ruta absoluta local.");
            if (!string.Equals(Path.GetExtension(path), ".dwg", StringComparison.OrdinalIgnoreCase)) throw new RpcException(400, "Solo se importan archivos .dwg.");
            if (!File.Exists(path)) throw new RpcException(400, "No existe el archivo: " + path);
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (!(view is ViewPlan) && view.ViewType != ViewType.DraftingView) throw new RpcException(400, "Importa el DWG en una planta o vista de dibujo (view_id).");
            string unit = (OptStr(p, "unit") ?? "meter").ToLowerInvariant();
            ImportUnit u = unit == "millimeter" ? ImportUnit.Millimeter : unit == "centimeter" ? ImportUnit.Centimeter : unit == "foot" ? ImportUnit.Foot : unit == "inch" ? ImportUnit.Inch : ImportUnit.Meter;
            return InTransaction(doc, "Claude MCP: import_cad", () =>
            {
                var o = new DWGImportOptions { Unit = u, Placement = ImportPlacement.Origin, ColorMode = ImportColorMode.BlackAndWhite, OrientToView = true };
                if (!doc.Import(path, o, view, out ElementId id)) throw new RpcException(500, "Revit no pudo importar el DWG.");
                return new Dictionary<string, object> { ["id"] = id.Value, ["view"] = view.Name, ["unit"] = unit };
            });
        }
    }
}
