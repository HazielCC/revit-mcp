// RevitMcp: familias. list_families (solo lectura), load_family (carga un .rfa LOCAL en el proyecto; el archivo
// original no se toca) y place_family_instance (nivel, anfitrion en muro o en cara de piso/muro).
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
        private sealed class KeepExistingFamilies : IFamilyLoadOptions
        {
            public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues) { overwriteParameterValues = false; return false; }
            public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
            { source = FamilySource.Family; overwriteParameterValues = false; return false; }
        }

        private static Dictionary<string, object> SymbolInfo(Document doc, ElementId id)
        {
            var s = doc.GetElement(id) as FamilySymbol;
            return new Dictionary<string, object> { ["id"] = id.Value, ["name"] = s?.Name, ["active"] = s?.IsActive };
        }

        private static Dictionary<string, object> FamilyInfo(Document doc, Family f, int maxTypes)
        {
            var ids = f.GetFamilySymbolIds().ToList();
            return new Dictionary<string, object>
            {
                ["id"] = f.Id.Value,
                ["name"] = f.Name,
                ["category"] = f.FamilyCategory?.Name,
                ["placement"] = f.FamilyPlacementType.ToString(),
                ["in_place"] = f.IsInPlace,
                ["type_count"] = ids.Count,
                ["types"] = ids.Take(maxTypes).Select(i => SymbolInfo(doc, i)).ToList(),
            };
        }

        private static object ListFamilies(Document doc, JsonElement p)
        {
            BuiltInCategory? cat = null;
            if (p.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
                cat = ResolveCategory(c.GetString());
            string contains = p.TryGetProperty("name_contains", out var nc) && nc.ValueKind == JsonValueKind.String ? nc.GetString() : null;
            int limit = Limit(p), total = 0;
            var items = new List<object>();
            foreach (var f in new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>().OrderBy(x => x.Name))
            {
                if (cat.HasValue && (f.FamilyCategory == null || f.FamilyCategory.BuiltInCategory != cat.Value)) continue;
                if (!string.IsNullOrWhiteSpace(contains) && f.Name.IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                total++;
                if (items.Count < limit) items.Add(FamilyInfo(doc, f, 20));
            }
            return new Dictionary<string, object> { ["total"] = total, ["returned"] = items.Count, ["families"] = items };
        }

        private static object LoadFamilyFile(Document doc, JsonElement p)
        {
            if (doc.IsFamilyDocument) throw new RpcException(409, "El documento activo es una familia; carga familias en un proyecto.");
            var path = RequirePath(p, "path", ".rfa");
            if (!File.Exists(path)) throw new RpcException(400, "No existe el archivo: " + path);
            var fi = new FileInfo(path);
            if (fi.Length > 200L * 1024 * 1024) throw new RpcException(400, "El archivo .rfa pesa mas de 200 MB.");
            string famName = Path.GetFileNameWithoutExtension(path);
            return InTransaction(doc, "Claude MCP: load_family", () =>
            {
                Family fam;
                bool loaded;
                try { loaded = doc.LoadFamily(path, new KeepExistingFamilies(), out fam); }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex) { throw new RpcException(400, "Revit no pudo leer la familia (archivo danado, de otra version o no es una familia): " + ex.Message); }
                if (fam == null)
                    fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                        .FirstOrDefault(f => string.Equals(f.Name, famName, StringComparison.OrdinalIgnoreCase));
                if (fam == null) throw new RpcException(400, "Revit no cargo la familia '" + famName + "' (puede ser de una version mas nueva).");
                var info = FamilyInfo(doc, fam, 50);
                info["already_loaded"] = !loaded;
                if (!loaded) info["note"] = "La familia ya estaba en el proyecto; se conserva la existente (no se sobrescribe).";
                return info;
            });
        }

        private static PlanarFace NearestFace(Document doc, IList<Reference> refs, XYZ pt, out Reference best)
        {
            PlanarFace bestFace = null; best = null; double bestD = double.MaxValue;
            foreach (var r in refs)
            {
                var f = doc.GetElement(r).GetGeometryObjectFromReference(r) as PlanarFace;
                if (f == null) continue;
                var pr = f.Project(pt);
                if (pr != null && pr.Distance < bestD) { bestD = pr.Distance; bestFace = f; best = r; }
            }
            return bestFace;
        }

        private static object PlaceFamilyInstance(Document doc, JsonElement p)
        {
            var sym = GetElement(doc, GetLong(p, "type_id")) as FamilySymbol;
            if (sym == null) throw new RpcException(400, "type_id no es un tipo de familia (usa list_families o load_family).");
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            double elev = p.TryGetProperty("elevation_m", out var ev) && ev.ValueKind == JsonValueKind.Number ? ev.GetDouble() : 0;
            if (Math.Abs(elev) > 1000) throw new RpcException(400, "elevation_m fuera de rango.");
            double rotDeg = p.TryGetProperty("rotation_deg", out var rv) && rv.ValueKind == JsonValueKind.Number ? rv.GetDouble() : 0;
            if (Math.Abs(rotDeg) > 3600) throw new RpcException(400, "rotation_deg fuera de rango.");
            var pt = GetPoint(p, "point", level.Elevation + elev / FtToM);
            Element host = null;
            if (p.TryGetProperty("host_id", out var hv) && hv.ValueKind == JsonValueKind.Number && hv.TryGetInt64(out var hid))
                host = GetElement(doc, hid);
            var fam = sym.Family;
            var placement = fam.FamilyPlacementType;
            double rot = rotDeg * Math.PI / 180.0;

            return InTransaction(doc, "Claude MCP: place_family_instance", () =>
            {
                if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                FamilyInstance inst;
                switch (placement)
                {
                    case FamilyPlacementType.OneLevelBased:
                    case FamilyPlacementType.TwoLevelsBased:
                        inst = doc.Create.NewFamilyInstance(pt, sym, level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                        // Revit toma la Z del punto como desfase sobre el nivel en este overload,
                        // asi que la elevacion del nivel quedaba sumada dos veces: fijar el desfase explicito.
                        {
                            var off = inst.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                                      ?? inst.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)
                                      ?? inst.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);   // columnas (dos niveles)
                            if (off != null && !off.IsReadOnly) off.Set(elev / FtToM);
                        }
                        if (Math.Abs(rot) > 1e-9)
                            ElementTransformUtils.RotateElement(doc, inst.Id, Line.CreateBound(pt, pt + XYZ.BasisZ), rot);
                        break;
                    case FamilyPlacementType.OneLevelBasedHosted:
                        if (!(host is Wall)) throw new RpcException(400, "Esta familia va alojada en un muro: pasa host_id con el id del muro (ej. puertas y ventanas).");
                        inst = doc.Create.NewFamilyInstance(pt, sym, host, level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                        break;
                    case FamilyPlacementType.WorkPlaneBased:
                        {
                            if (host == null) throw new RpcException(400, "Esta familia se apoya en una cara (basada en plano de trabajo): pasa host_id con el id de un piso (se coloca sobre su cara superior) o de un muro (sobre su cara mas cercana).");
                            Reference faceRef; PlanarFace face; XYZ dir;
                            if (host is Floor fl)
                            {
                                face = NearestFace(doc, HostObjectUtils.GetTopFaces(fl), pt, out faceRef);
                                dir = new XYZ(Math.Cos(rot), Math.Sin(rot), 0);
                            }
                            else if (host is Wall w)
                            {
                                var refs = HostObjectUtils.GetSideFaces(w, ShellLayerType.Exterior).Concat(HostObjectUtils.GetSideFaces(w, ShellLayerType.Interior)).ToList();
                                face = NearestFace(doc, refs, pt, out faceRef);
                                dir = (w.Location as LocationCurve)?.Curve is Line ln ? ln.Direction : XYZ.BasisX;
                            }
                            else throw new RpcException(400, "host_id debe ser un piso o un muro para familias basadas en cara.");
                            if (face == null) throw new RpcException(400, "No se encontro una cara plana del anfitrion para colocar la familia.");
                            var onFace = face.Project(pt).XYZPoint;
                            inst = doc.Create.NewFamilyInstance(faceRef, onFace, dir, sym);
                            break;
                        }
                    default:
                        throw new RpcException(400, "Tipo de colocacion '" + placement + "' aun no soportado (se soporta: basada en nivel, en muro, en cara de piso/muro).");
                }
                doc.Regenerate();
                var res = El(inst);
                res["family"] = fam.Name;
                res["type"] = sym.Name;
                res["placement"] = placement.ToString();
                res["level"] = (doc.GetElement(inst.LevelId) as Level)?.Name ?? level.Name;
                if (inst.Location is LocationPoint lp) res["location_m"] = Pt(lp.Point);
                res["host"] = inst.Host == null ? null : El(inst.Host);
                var cm = inst.MEPModel?.ConnectorManager;
                if (cm != null)
                {
                    int total = 0, conn = 0;
                    foreach (Connector c in cm.Connectors) { total++; if (c.IsConnected) conn++; }
                    res["connectors"] = new Dictionary<string, object> { ["total"] = total, ["connected"] = conn };
                }
                return res;
            });
        }
    }
}
