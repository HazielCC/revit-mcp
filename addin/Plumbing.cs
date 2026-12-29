// RevitMcp: plomeria y cantidades. list_pipe_types, list_connectors, create_pipe (por puntos, con pendiente, o desde el
// conector de un aparato), connect_pipes (union o codo), get_quantities (cantidades por tipo/nivel) y create_wall_loop.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static ConnectorManager ManagerOf(Element el) => ConnectorsOf(el);

        private static List<Connector> ConnectorList(Element el)
        {
            var cm = ManagerOf(el);
            var list = new List<Connector>();
            if (cm != null) foreach (Connector c in cm.Connectors) list.Add(c);
            return list.OrderBy(c => c.Id).ToList();
        }

        private static Dictionary<string, object> ConnInfo(int index, Connector c)
        {
            var d = new Dictionary<string, object>
            {
                ["index"] = index,
                ["domain"] = c.Domain.ToString(),
                ["shape"] = c.Shape.ToString(),
                ["origin_m"] = Pt(c.Origin),
                ["direction"] = new[] { Math.Round(c.CoordinateSystem.BasisZ.X, 3), Math.Round(c.CoordinateSystem.BasisZ.Y, 3), Math.Round(c.CoordinateSystem.BasisZ.Z, 3) },
                ["connected"] = c.IsConnected,
            };
            try { if (c.Shape == ConnectorProfileType.Round) d["diameter_mm"] = Math.Round(c.Radius * 2 * FtToM * 1000, 1); } catch { }
            try { if (c.Domain == Domain.DomainPiping) d["system"] = c.PipeSystemType.ToString(); } catch { }
            if (c.IsConnected)
                d["connected_to"] = c.AllRefs.Cast<Connector>().Where(r => r.Owner != null && r.Owner.Id != c.Owner.Id).Select(r => r.Owner.Id.Value).Distinct().ToList();
            return d;
        }

        private static object ListConnectors(Document doc, JsonElement p)
        {
            var el = GetElement(doc, GetLong(p, "element_id"));
            var list = ConnectorList(el);
            if (ManagerOf(el) == null) throw new RpcException(400, "El elemento no tiene conectores MEP.");
            return new Dictionary<string, object>
            {
                ["element"] = El(el),
                ["connectors"] = list.Select((c, i) => ConnInfo(i, c)).ToList(),
                ["note"] = "'index' es el orden estable para usar en create_pipe (from_connector_index) y connect_pipes.",
            };
        }

        private static object ListPipeTypes(Document doc)
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().OrderBy(t => t.Name)
                .Select(t => new Dictionary<string, object> { ["id"] = t.Id.Value, ["name"] = t.Name }).ToList();
            var systems = new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>().OrderBy(t => t.Name)
                .Select(t => new Dictionary<string, object> { ["id"] = t.Id.Value, ["name"] = t.Name, ["classification"] = t.SystemClassification.ToString() }).ToList();
            var segs = new FilteredElementCollector(doc).OfClass(typeof(PipeSegment)).Cast<PipeSegment>().Select(s => s.Name).OrderBy(n => n).ToList();
            return new Dictionary<string, object>
            {
                ["pipe_types"] = types, ["system_types"] = systems, ["segments"] = segs,
                ["note"] = types.Count == 0 ? "Este proyecto no tiene tipos de tuberia: usa una plantilla de plomeria (p. ej. Plumbing-Default_Metric.rte) al crearlo." : null,
            };
        }

        private static T FindNamed<T>(Document doc, string name, string what) where T : Element
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>().ToList();
            var hit = all.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                      ?? all.FirstOrDefault(x => x.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            if (hit == null) throw new RpcException(400, "No existe " + what + " '" + name + "'. Disponibles: " + string.Join(", ", all.Select(x => x.Name).Take(15)));
            return hit;
        }

        private static string OptStr(JsonElement p, string key)
        {
            return p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        }

        private static double OptNum(JsonElement p, string key, double def)
        {
            return p.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;
        }

        private static object CreatePipe(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            double dMm = OptNum(p, "diameter_mm", 0);
            if (p.TryGetProperty("diameter_mm", out _) && (dMm < 5 || dMm > 2000)) throw new RpcException(400, "diameter_mm debe estar entre 5 y 2000.");
            double slope = OptNum(p, "slope_percent", 0);
            if (slope < 0 || slope > 50) throw new RpcException(400, "slope_percent debe estar entre 0 y 50 (baja el extremo final).");
            PipeType ptype = OptStr(p, "pipe_type") != null ? FindNamed<PipeType>(doc, OptStr(p, "pipe_type"), "el tipo de tuberia")
                : new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().OrderBy(t => t.Name).FirstOrDefault();
            if (ptype == null) throw new RpcException(400, "El proyecto no tiene tipos de tuberia (usa una plantilla de plomeria).");

            Connector startConn = null; XYZ start = null;
            if (p.TryGetProperty("from_element_id", out var fe) && fe.ValueKind == JsonValueKind.Number)
            {
                var el = GetElement(doc, fe.GetInt64());
                var list = ConnectorList(el);
                int idx = (int)OptNum(p, "from_connector_index", 0);
                if (idx < 0 || idx >= list.Count) throw new RpcException(400, "from_connector_index fuera de rango (el elemento tiene " + list.Count + " conectores; usa list_connectors).");
                startConn = list[idx];
                if (startConn.Domain != Domain.DomainPiping) throw new RpcException(400, "Ese conector no es de tuberia.");
                if (startConn.IsConnected) throw new RpcException(409, "Ese conector ya esta conectado.");
                start = startConn.Origin;
            }
            else
            {
                if (!p.TryGetProperty("start", out _)) throw new RpcException(400, "Indica 'start' [x,y] o 'from_element_id'.");
                start = GetPoint(p, "start", level.Elevation + OptNum(p, "start_elevation_m", 0) / FtToM);
            }
            if (!p.TryGetProperty("end", out _)) throw new RpcException(400, "Falta 'end' [x, y].");
            var endXY = GetPoint(p, "end", 0);
            double horiz = new XYZ(endXY.X - start.X, endXY.Y - start.Y, 0).GetLength();
            double endZ;
            if (p.TryGetProperty("end_elevation_m", out var ee) && ee.ValueKind == JsonValueKind.Number) endZ = level.Elevation + ee.GetDouble() / FtToM;
            else endZ = start.Z - horiz * slope / 100.0;
            var end = new XYZ(endXY.X, endXY.Y, endZ);
            if (start.DistanceTo(end) < Math.Max(doc.Application.ShortCurveTolerance, 0.05)) throw new RpcException(400, "La tuberia es demasiado corta.");

            if (startConn != null)
            {
                var dir = (end - start).Normalize(); var cd = startConn.CoordinateSystem.BasisZ;
                if (dir.DotProduct(cd) < 0.99)
                {
                    var tip = start + cd * (1.0 / FtToM);
                    throw new RpcException(400, "La tuberia debe salir en la direccion del conector, que apunta a (" +
                        Math.Round(cd.X, 2) + ", " + Math.Round(cd.Y, 2) + ", " + Math.Round(cd.Z, 2) + "). Con 'end' = [" +
                        Math.Round(tip.X * FtToM, 3) + ", " + Math.Round(tip.Y * FtToM, 3) + "] y end_elevation_m = " +
                        Math.Round((tip.Z - level.Elevation) * FtToM, 3) + " sale 1 m en esa direccion; despues une el siguiente tramo con connect_pipes.");
                }
            }
            ElementId sysId = null;
            if (startConn == null)
            {
                var sys = OptStr(p, "system_type") != null ? FindNamed<PipingSystemType>(doc, OptStr(p, "system_type"), "el sistema")
                    : new FilteredElementCollector(doc).OfClass(typeof(PipingSystemType)).Cast<PipingSystemType>()
                        .OrderBy(t => t.SystemClassification == MEPSystemClassification.Sanitary ? 0 : 1).ThenBy(t => t.Name).FirstOrDefault();
                if (sys == null) throw new RpcException(400, "No hay tipos de sistema de tuberia en el proyecto.");
                sysId = sys.Id;
            }

            return InTransaction(doc, "Claude MCP: create_pipe", () =>
            {
                Pipe pipe = startConn != null
                    ? Pipe.Create(doc, ptype.Id, level.Id, startConn, end)
                    : Pipe.Create(doc, sysId, ptype.Id, level.Id, start, end);
                if (dMm > 0)
                {
                    var dp = pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM);
                    if (dp == null || dp.IsReadOnly || !dp.Set(dMm / 1000.0 / FtToM))
                        throw new RpcException(400, "No se pudo fijar el diametro " + dMm + " mm.");
                }
                doc.Regenerate();
                var res = El(pipe);
                res["type"] = ptype.Name;
                res["system"] = (doc.GetElement(pipe.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId() ?? ElementId.InvalidElementId))?.Name;
                res["diameter_mm"] = Math.Round(pipe.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble() * FtToM * 1000, 1);
                res["length_m"] = Math.Round(pipe.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH).AsDouble() * FtToM, 3);
                res["start_m"] = Pt(start); res["end_m"] = Pt(end);
                res["slope_percent"] = horiz > 1e-6 ? Math.Round((start.Z - end.Z) / horiz * 100, 2) : 0;
                res["connected_to_start"] = startConn != null;
                return res;
            });
        }

        private static Connector PickConnector(Document doc, JsonElement spec, string key, out Element owner)
        {
            if (!spec.TryGetProperty(key, out var s) || s.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Falta '" + key + "' {element_id, connector_index?}.");
            owner = GetElement(doc, GetLong(s, "element_id"));
            var list = ConnectorList(owner);
            if (list.Count == 0) throw new RpcException(400, key + ": el elemento " + owner.Id.Value + " no tiene conectores.");
            if (s.TryGetProperty("connector_index", out var ix) && ix.ValueKind == JsonValueKind.Number)
            {
                int i = ix.GetInt32();
                if (i < 0 || i >= list.Count) throw new RpcException(400, key + ": connector_index fuera de rango (0.." + (list.Count - 1) + ").");
                return list[i];
            }
            return null;   // se elige el par mas cercano
        }

        private static object ConnectPipes(Document doc, JsonElement p)
        {
            Element ea, eb;
            var ca = PickConnector(doc, p, "a", out ea);
            var cb = PickConnector(doc, p, "b", out eb);
            if (ea.Id == eb.Id) throw new RpcException(400, "a y b son el mismo elemento.");
            var la = ca != null ? new List<Connector> { ca } : ConnectorList(ea).Where(c => !c.IsConnected && c.Domain == Domain.DomainPiping).ToList();
            var lb = cb != null ? new List<Connector> { cb } : ConnectorList(eb).Where(c => !c.IsConnected && c.Domain == Domain.DomainPiping).ToList();
            Connector bestA = null, bestB = null; double best = double.MaxValue;
            foreach (var x in la) foreach (var y in lb) { double d = x.Origin.DistanceTo(y.Origin); if (d < best) { best = d; bestA = x; bestB = y; } }
            if (bestA == null) throw new RpcException(409, "No hay conectores de tuberia libres para unir.");
            if (bestA.IsConnected || bestB.IsConnected) throw new RpcException(409, "Alguno de los conectores ya esta conectado.");
            double maxM = OptNum(p, "max_gap_m", 1.0);
            if (best * FtToM > maxM) throw new RpcException(400, "Los conectores mas cercanos estan a " + Math.Round(best * FtToM, 2) + " m (maximo " + maxM + " m; sube max_gap_m o acerca las tuberias).");
            return InTransaction(doc, "Claude MCP: connect_pipes", () =>
            {
                string how; ElementId fit = null;
                bool opposite = bestA.CoordinateSystem.BasisZ.DotProduct(bestB.CoordinateSystem.BasisZ) < -0.999;
                if (best < 1e-3 && opposite) { bestA.ConnectTo(bestB); how = "directa"; }
                else if (opposite && Math.Abs(bestA.CoordinateSystem.BasisZ.CrossProduct(bestB.Origin - bestA.Origin).GetLength()) < 1e-3)
                {
                    fit = doc.Create.NewUnionFitting(bestA, bestB).Id; how = "union";
                }
                else { fit = doc.Create.NewElbowFitting(bestA, bestB).Id; how = "codo"; }
                doc.Regenerate();
                return new Dictionary<string, object>
                {
                    ["connection"] = how, ["fitting_id"] = fit?.Value, ["gap_m"] = Math.Round(best * FtToM, 4),
                    ["a"] = El(ea), ["b"] = El(eb),
                };
            });
        }

        // ---------------------------------------------------------------- cantidades
        private static object GetQuantities(Document doc, JsonElement p)
        {
            var bic = ResolveCategory(GetString(p, "category"));
            string by = OptStr(p, "group_by") ?? "type";
            if (by != "type" && by != "level" && by != "none") throw new RpcException(400, "group_by: type, level o none.");
            string tn = OptStr(p, "type_name");
            var rows = new Dictionary<string, double[]>();   // count, area m2, volume m3, length m
            int total = 0;
            foreach (var e in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
            {
                string typeName = (doc.GetElement(e.GetTypeId()) as ElementType)?.Name ?? "(sin tipo)";
                if (tn != null && typeName.IndexOf(tn, StringComparison.OrdinalIgnoreCase) < 0) continue;
                string key = by == "none" ? "(total)" : by == "level" ? ((doc.GetElement(e.LevelId) as Level)?.Name ?? "(sin nivel)") : typeName;
                if (!rows.TryGetValue(key, out var r)) rows[key] = r = new double[4];
                r[0]++; total++;
                double Prm(BuiltInParameter b) { try { var q = e.get_Parameter(b); return q != null && q.HasValue ? q.AsDouble() : 0; } catch { return 0; } }
                double area = Prm(BuiltInParameter.HOST_AREA_COMPUTED); if (area == 0 && e is Autodesk.Revit.DB.Architecture.Room rm) area = rm.Area;
                r[1] += area * SqFtToSqM;
                r[2] += Prm(BuiltInParameter.HOST_VOLUME_COMPUTED) * FtToM * FtToM * FtToM;
                r[3] += Prm(BuiltInParameter.CURVE_ELEM_LENGTH) * FtToM;
            }
            var list = rows.OrderBy(k => k.Key).Select(k => new Dictionary<string, object>
            {
                ["group"] = k.Key, ["count"] = (int)k.Value[0], ["area_m2"] = Math.Round(k.Value[1], 3),
                ["volume_m3"] = Math.Round(k.Value[2], 3), ["length_m"] = Math.Round(k.Value[3], 3),
            }).ToList();
            return new Dictionary<string, object>
            {
                ["category"] = GetString(p, "category"), ["group_by"] = by, ["total_elements"] = total, ["groups"] = list,
                ["note"] = "Area/volumen/longitud solo aparecen si el elemento los calcula (muros, pisos, tuberias...); si no, 0.",
            };
        }

        // ---------------------------------------------------------------- muros por polígono
        private static object CreateWallLoop(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            if (!p.TryGetProperty("points", out var arr) || arr.ValueKind != JsonValueKind.Array) throw new RpcException(400, "Falta 'points'.");
            int n = arr.GetArrayLength();
            bool closed = !(p.TryGetProperty("closed", out var cl) && cl.ValueKind == JsonValueKind.False);
            if (n < (closed ? 3 : 2) || n > 100) throw new RpcException(400, "'points' necesita " + (closed ? 3 : 2) + " a 100 puntos [x, y].");
            var pts = new List<XYZ>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2 || e[0].ValueKind != JsonValueKind.Number || e[1].ValueKind != JsonValueKind.Number)
                    throw new RpcException(400, "Cada punto debe ser [x, y] en metros.");
                pts.Add(new XYZ(e[0].GetDouble() / FtToM, e[1].GetDouble() / FtToM, level.Elevation));
            }
            double h = OptNum(p, "height_m", 3.0);
            if (h <= 0 || h > 1000) throw new RpcException(400, "height_m debe estar entre 0 y 1000 m.");
            WallType type = OptStr(p, "wall_type") != null ? FindNamed<WallType>(doc, OptStr(p, "wall_type"), "el tipo de muro") : null;
            int segs = closed ? n : n - 1;
            var lines = new List<Line>();
            for (int i = 0; i < segs; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % n];
                if (a.DistanceTo(b) < Math.Max(doc.Application.ShortCurveTolerance, 0.01)) throw new RpcException(400, "Los puntos " + i + " y " + ((i + 1) % n) + " coinciden o estan demasiado cerca.");
                lines.Add(Line.CreateBound(a, b));
            }
            return InTransaction(doc, "Claude MCP: create_wall_loop", () =>
            {
                var ids = new List<long>(); double total = 0;
                foreach (var ln in lines)
                {
                    var w = type != null ? Wall.Create(doc, ln, type.Id, level.Id, h / FtToM, 0, false, false) : Wall.Create(doc, ln, level.Id, false);
                    if (type == null) w.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.Set(h / FtToM);
                    ids.Add(w.Id.Value); total += ln.Length * FtToM;
                }
                return new Dictionary<string, object> { ["id"] = ids[0], ["wall_ids"] = ids, ["count"] = ids.Count, ["total_length_m"] = Math.Round(total, 3), ["closed"] = closed };
            });
        }
    }
}
