// RevitMcp: ruteo automatico de tuberias (route_pipe) y ramales en T (connect_branch).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Plumbing;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static Connector FreeEnd(Document doc, JsonElement spec, string key, out Element owner)
        {
            var c = PickConnector(doc, spec, key, out owner);
            if (c != null) return c;
            var free = ConnectorList(owner).Where(x => !x.IsConnected && x.Domain == Domain.DomainPiping).ToList();
            if (free.Count == 0) throw new RpcException(409, key + ": el elemento " + owner.Id.Value + " no tiene conectores de tuberia libres.");
            if (free.Count > 1) throw new RpcException(400, key + ": el elemento tiene varios conectores libres; indica connector_index (list_connectors).");
            return free[0];
        }

        private static Connector NearestConn(Element el, XYZ pt)
        {
            return ConnectorList(el).OrderBy(c => c.Origin.DistanceTo(pt)).First();
        }

        private static string JoinConnectors(Document doc, Connector a, Connector b, List<long> fittings)
        {
            double gap = a.Origin.DistanceTo(b.Origin);
            double dot = a.CoordinateSystem.BasisZ.DotProduct(b.CoordinateSystem.BasisZ);
            if (gap < 1e-3 && dot < -0.999) { a.ConnectTo(b); return "directa"; }
            if (dot < -0.999) { fittings.Add(doc.Create.NewUnionFitting(a, b).Id.Value); return "union"; }
            fittings.Add(doc.Create.NewElbowFitting(a, b).Id.Value);
            return "codo";
        }

        private static object RoutePipe(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            Element ea, eb;
            var ca = FreeEnd(doc, p, "from", out ea); var cb = FreeEnd(doc, p, "to", out eb);
            if (ea.Id == eb.Id) throw new RpcException(400, "from y to son el mismo elemento.");
            if (ca.Domain != Domain.DomainPiping || cb.Domain != Domain.DomainPiping) throw new RpcException(400, "Los dos conectores deben ser de tuberia.");
            if (ca.IsConnected || cb.IsConnected) throw new RpcException(409, "Alguno de los conectores ya esta conectado.");
            double stub = OptNum(p, "stub_m", 0.2) / FtToM;
            if (stub < 0.06 || stub > 30 / FtToM) throw new RpcException(400, "stub_m debe estar entre 0.02 y 30 m.");
            bool hasSlope = p.TryGetProperty("slope_percent", out var sv) && sv.ValueKind == JsonValueKind.Number;
            double slopePct = hasSlope ? sv.GetDouble() : 0;
            if (hasSlope && (slopePct < 0 || slopePct > 50)) throw new RpcException(400, "slope_percent debe estar entre 0 y 50.");
            double minSlope = OptNum(p, "min_slope_percent", 0.5);
            bool yFirst = string.Equals(OptStr(p, "first_axis"), "y", StringComparison.OrdinalIgnoreCase);
            double dMm = OptNum(p, "diameter_mm", 0);
            if (p.TryGetProperty("diameter_mm", out _) && (dMm < 5 || dMm > 2000)) throw new RpcException(400, "diameter_mm debe estar entre 5 y 2000.");
            var ptype = OptStr(p, "pipe_type") != null ? FindNamed<PipeType>(doc, OptStr(p, "pipe_type"), "el tipo de tuberia")
                : new FilteredElementCollector(doc).OfClass(typeof(PipeType)).Cast<PipeType>().OrderBy(t => t.Name).FirstOrDefault()
                  ?? throw new RpcException(400, "El proyecto no tiene tipos de tuberia (usa una plantilla de plomeria).");

            XYZ A0 = ca.Origin, B0 = cb.Origin, dA = ca.CoordinateSystem.BasisZ, dB = cb.CoordinateSystem.BasisZ;
            XYZ A1 = A0 + dA * stub, B1 = B0 + dB * stub;
            var pts = new List<XYZ> { A0, A1 };
            double dx = B1.X - A1.X, dy = B1.Y - A1.Y;
            XYZ corner = null;
            if (Math.Abs(dx) > 1e-3 && Math.Abs(dy) > 1e-3) corner = yFirst ? new XYZ(A1.X, B1.Y, 0) : new XYZ(B1.X, A1.Y, 0);
            double H = Math.Abs(dx) + Math.Abs(dy);
            bool bVertical = Math.Abs(dB.Z) > 0.9;
            double zEnd;                      // cota del final del tramo inclinado
            double achieved;                  // pendiente real %
            if (hasSlope)
            {
                zEnd = A1.Z - H * slopePct / 100.0; achieved = slopePct;
                if (H < 1e-3 && Math.Abs(zEnd - B1.Z) > 1e-3 && !bVertical) throw new RpcException(400, "Los conectores estan alineados en planta; no hay recorrido horizontal para aplicar pendiente.");
            }
            else
            {
                if (H < 1e-3) { zEnd = B1.Z; achieved = 0; }
                else
                {
                    zEnd = B1.Z; achieved = (A1.Z - B1.Z) / H * 100.0;
                    if (achieved < minSlope)
                        throw new RpcException(400, "Entre los dos conectores la caida natural es " + Math.Round(achieved, 2) + " % (minimo " + minSlope + " %). Pasa slope_percent (p. ej. 2) para forzarla con un tramo vertical final, o baja el conector destino / sube el origen. A queda a z=" + Math.Round((A1.Z - level.Elevation) * FtToM, 3) + " m y B a z=" + Math.Round((B1.Z - level.Elevation) * FtToM, 3) + " m sobre el nivel.");
                    if (achieved > 50) throw new RpcException(400, "La caida natural (" + Math.Round(achieved, 1) + " %) es excesiva; usa un tramo vertical (conector destino vertical).");
                }
            }
            XYZ At(double x, double y, double along) => new XYZ(x, y, H < 1e-3 ? A1.Z : A1.Z - (A1.Z - zEnd) * (along / H));
            if (corner != null) pts.Add(At(corner.X, corner.Y, Math.Abs(corner.X - A1.X) + Math.Abs(corner.Y - A1.Y)));
            bool needVerticalEnd = Math.Abs(zEnd - B1.Z) > 2e-3;
            if (needVerticalEnd)
            {
                if (!bVertical) throw new RpcException(400, "Con slope_percent=" + slopePct + " el tramo inclinado termina a z=" + Math.Round((zEnd - level.Elevation) * FtToM, 3) + " m, pero el conector destino esta a z=" + Math.Round((B1.Z - level.Elevation) * FtToM, 3) + " m y no es vertical: no puedo cerrar con un tramo vertical. Quita slope_percent para que se calcule, o ajusta la altura.");
                pts.Add(new XYZ(B1.X, B1.Y, zEnd));              // fin del tramo inclinado (sobre/bajo el conector destino)
            }
            else pts.Add(new XYZ(B1.X, B1.Y, B1.Z));
            pts.Add(B0);
            // quitar puntos repetidos
            var path = new List<XYZ> { pts[0] };
            foreach (var q in pts.Skip(1)) if (q.DistanceTo(path[path.Count - 1]) > 0.02) path.Add(q);
            if (path.Count < 2) throw new RpcException(400, "Los conectores coinciden.");
            for (int i = 0; i + 1 < path.Count; i++)
                if (path[i].DistanceTo(path[i + 1]) < 0.05)
                    throw new RpcException(400, "Un tramo resulta de menos de 1.5 cm; aumenta stub_m o separa los conectores.");
            // direccion de entrada al destino: la ultima tuberia debe llegar de frente al conector (opuesta a su direccion)
            var lastDir = (path[path.Count - 1] - path[path.Count - 2]).Normalize();
            if (lastDir.DotProduct(-dB) < 0.99)
                throw new RpcException(400, "La tuberia no puede llegar de frente al conector destino (apunta a " + Math.Round(dB.X, 2) + ", " + Math.Round(dB.Y, 2) + ", " + Math.Round(dB.Z, 2) + "). Revisa que el destino no este 'detras' del origen o usa otro stub_m.");

            double diaFt = dMm > 0 ? dMm / 1000.0 / FtToM : 0;
            return InTransaction(doc, "Claude MCP: route_pipe", () =>
            {
                var pipes = new List<Pipe>(); var fittings = new List<long>();
                var first = Pipe.Create(doc, ptype.Id, level.Id, ca, path[1]);
                pipes.Add(first);
                var sysId = first.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId() ?? ElementId.InvalidElementId;
                if (diaFt > 0) first.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(diaFt);
                double dia = first.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).AsDouble();
                for (int i = 1; i + 1 < path.Count; i++)
                {
                    var pp = Pipe.Create(doc, sysId, ptype.Id, level.Id, path[i], path[i + 1]);
                    pp.get_Parameter(BuiltInParameter.RBS_PIPE_DIAMETER_PARAM).Set(dia);
                    pipes.Add(pp);
                }
                doc.Regenerate();
                var how = new List<string>();
                for (int i = 0; i + 1 < pipes.Count; i++)
                {
                    var c1 = NearestConn(pipes[i], path[i + 1]); var c2 = NearestConn(pipes[i + 1], path[i + 1]);
                    how.Add(JoinConnectors(doc, c1, c2, fittings));
                }
                var cEnd = NearestConn(pipes[pipes.Count - 1], B0);
                how.Add(JoinConnectors(doc, cEnd, cb, fittings));
                doc.Regenerate();
                double len = pipes.Sum(x => x.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH).AsDouble());
                return new Dictionary<string, object>
                {
                    ["id"] = pipes[0].Id.Value, ["pipe_ids"] = pipes.Select(x => x.Id.Value).ToList(), ["fitting_ids"] = fittings,
                    ["segments"] = pipes.Count, ["connections"] = how, ["length_m"] = Math.Round(len * FtToM, 3),
                    ["slope_percent"] = Math.Round(achieved, 2), ["diameter_mm"] = Math.Round(dia * FtToM * 1000, 1),
                    ["path_m"] = path.Select(Pt).ToList(),
                    ["connected_from"] = El(ea), ["connected_to"] = El(eb),
                };
            });
        }

        private static object ConnectBranch(Document doc, JsonElement p)
        {
            var branch = GetElement(doc, GetLong(p, "branch_pipe")) as Pipe ?? throw new RpcException(400, "branch_pipe no es una tuberia.");
            var main = GetElement(doc, GetLong(p, "main_pipe")) as Pipe ?? throw new RpcException(400, "main_pipe no es una tuberia.");
            if (branch.Id == main.Id) throw new RpcException(400, "Deben ser tuberias distintas.");
            var curve = (main.Location as LocationCurve)?.Curve as Line ?? throw new RpcException(400, "main_pipe debe ser recta.");
            double tolFt = OptNum(p, "tolerance_mm", 10) / 304.8;
            Connector cbr = null; IntersectionResult hit = null; double best = double.MaxValue;
            foreach (var c in ConnectorList(branch).Where(x => !x.IsConnected && x.Domain == Domain.DomainPiping))
            {
                var pr = curve.Project(c.Origin);
                if (pr != null && pr.Distance < best) { best = pr.Distance; hit = pr; cbr = c; }
            }
            if (cbr == null) throw new RpcException(409, "branch_pipe no tiene extremos libres.");
            if (best > tolFt) throw new RpcException(400, "El extremo libre mas cercano de branch_pipe esta a " + Math.Round(best * 304.8, 1) + " mm del eje de main_pipe (tolerancia " + Math.Round(tolFt * 304.8) + " mm). Colocalo sobre el eje.");
            double param = hit.Parameter;
            double len = curve.Length;
            if (curve.GetEndPoint(0).DistanceTo(hit.XYZPoint) < 0.1 || curve.GetEndPoint(1).DistanceTo(hit.XYZPoint) < 0.1)
                throw new RpcException(400, "El ramal cae en un extremo de main_pipe; usa connect_pipes (codo/union), no una T.");
            return InTransaction(doc, "Claude MCP: connect_branch", () =>
            {
                var pt = hit.XYZPoint;
                var newId = PlumbingUtils.BreakCurve(doc, main.Id, pt);
                var second = doc.GetElement(newId) as Pipe ?? throw new RpcException(500, "No se pudo partir la tuberia principal.");
                doc.Regenerate();
                var c1 = NearestConn(main, pt); var c2 = NearestConn(second, pt);
                var tee = doc.Create.NewTeeFitting(c1, c2, cbr);
                doc.Regenerate();
                return new Dictionary<string, object>
                {
                    ["id"] = tee.Id.Value, ["fitting"] = "T", ["main_pipe"] = main.Id.Value, ["main_pipe_second_half"] = second.Id.Value,
                    ["branch_pipe"] = branch.Id.Value, ["gap_mm"] = Math.Round(best * 304.8, 2),
                };
            });
        }
    }
}
