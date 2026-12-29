// RevitMcp: herramientas de arquitectura de vivienda: editar muros, cambiar tipos, espejo, cielos rasos, vanos,
// huecos en pisos, barandales y voltear puertas/ventanas.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcp
{
    internal static partial class Tools
    {
        // ------------------------------------------------------------------ modify_wall
        private static object ModifyWall(Document doc, JsonElement p)
        {
            var wall = GetElement(doc, GetLong(p, "wall_id")) as Wall ?? throw new RpcException(400, "wall_id no es un muro.");
            bool hasStart = p.TryGetProperty("start", out _), hasEnd = p.TryGetProperty("end", out _);
            bool hasH = p.TryGetProperty("height_m", out var hv) && hv.ValueKind == JsonValueKind.Number;
            bool hasBo = p.TryGetProperty("base_offset_m", out var bv) && bv.ValueKind == JsonValueKind.Number;
            bool flip = p.TryGetProperty("flip", out var fv) && fv.ValueKind == JsonValueKind.True;
            if (!hasStart && !hasEnd && !hasH && !hasBo && !flip) throw new RpcException(400, "No hay nada que cambiar: indica start, end, height_m, base_offset_m o flip.");
            var lc = wall.Location as LocationCurve ?? throw new RpcException(400, "El muro no tiene curva de ubicacion.");
            Curve newCurve = null;
            if (hasStart || hasEnd)
            {
                if (!(lc.Curve is Line ln)) throw new RpcException(400, "Solo se pueden mover los extremos de muros rectos.");
                double z = ln.GetEndPoint(0).Z;
                var a = hasStart ? GetPoint(p, "start", z) : ln.GetEndPoint(0);
                var b = hasEnd ? GetPoint(p, "end", z) : ln.GetEndPoint(1);
                if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance * 5) throw new RpcException(400, "El muro quedaria demasiado corto (inicio y fin coinciden).");
                newCurve = Line.CreateBound(a, b);
            }
            double h = hasH ? hv.GetDouble() : 0, bo = hasBo ? bv.GetDouble() : 0;
            if (hasH && (h <= 0 || h > 1000)) throw new RpcException(400, "height_m debe estar entre 0 y 1000 m.");
            if (hasBo && Math.Abs(bo) > 1000) throw new RpcException(400, "base_offset_m fuera de rango.");
            return InTransaction(doc, "Claude MCP: modify_wall", () =>
            {
                if (newCurve != null)
                {
                    // un extremo unido a otro muro (esquina o en T) vuelve a pegarse al mover la curva: se suelta, se mueve y se vuelve a permitir la union
                    bool a0 = hasStart, a1 = hasEnd;
                    if (a0) WallUtils.DisallowWallJoinAtEnd(wall, 0);
                    if (a1) WallUtils.DisallowWallJoinAtEnd(wall, 1);
                    lc.Curve = newCurve;
                    if (a0) WallUtils.AllowWallJoinAtEnd(wall, 0);
                    if (a1) WallUtils.AllowWallJoinAtEnd(wall, 1);
                }
                if (hasBo) wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.Set(bo / FtToM);
                if (hasH) wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.Set(h / FtToM);
                if (flip) wall.Flip();
                doc.Regenerate();
                return new Dictionary<string, object>
                {
                    ["id"] = wall.Id.Value, ["length_m"] = Math.Round(lc.Curve.Length * FtToM, 3),
                    ["height_m"] = Math.Round((wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0) * FtToM, 3),
                };
            });
        }

        // ------------------------------------------------------------------ change_element_type
        private static object ChangeElementType(Document doc, JsonElement p)
        {
            var ids = ElementIdsArg(doc, p, 200);
            var first = doc.GetElement(ids.First());
            ElementId target;
            if (p.TryGetProperty("type_id", out var tid) && tid.ValueKind == JsonValueKind.Number)
            {
                var te = GetElement(doc, tid.GetInt64()) as ElementType ?? throw new RpcException(400, "type_id no es un tipo.");
                target = te.Id;
            }
            else
            {
                string name = GetString(p, "type_name").Trim();
                string fam = OptStr(p, "family");
                var cat = first.Category;
                var cands = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>()
                    .Where(t => t.Category != null && cat != null && t.Category.Id == cat.Id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)
                                && (fam == null || string.Equals(t.FamilyName, fam, StringComparison.OrdinalIgnoreCase))).ToList();
                if (cands.Count == 0)
                {
                    var names = new FilteredElementCollector(doc).WhereElementIsElementType().Cast<ElementType>().Where(t => t.Category != null && cat != null && t.Category.Id == cat.Id).Select(t => t.Name).Distinct().Take(20);
                    throw new RpcException(400, "No existe el tipo '" + name + "' para la categoria " + cat?.Name + ". Disponibles: " + string.Join(", ", names));
                }
                if (cands.Count > 1) throw new RpcException(400, "'" + name + "' coincide con " + cands.Count + " tipos de distintas familias; indica 'family' o 'type_id' (list_types).");
                target = cands[0].Id;
            }
            foreach (var id in ids) if (!doc.GetElement(id).IsValidType(target)) throw new RpcException(400, "El elemento " + id.Value + " no admite ese tipo (categoria o familia distinta).");
            return InTransaction(doc, "Claude MCP: change_element_type", () =>
            {
                int n = 0;
                foreach (var id in ids) { doc.GetElement(id).ChangeTypeId(target); n++; }
                return new Dictionary<string, object> { ["changed"] = n, ["type"] = doc.GetElement(target).Name };
            });
        }

        // ------------------------------------------------------------------ mirror_elements
        private static object MirrorElementsTool(Document doc, JsonElement p)
        {
            var ids = ElementIdsArg(doc, p, 200);
            var a = GetPoint(p, "axis_start", 0); var b = GetPoint(p, "axis_end", 0);
            if (a.DistanceTo(b) < 0.01) throw new RpcException(400, "El eje de simetria es demasiado corto.");
            bool copy = !(p.TryGetProperty("copy", out var cv) && cv.ValueKind == JsonValueKind.False);
            var d = (b - a).Normalize();
            var plane = Plane.CreateByNormalAndOrigin(new XYZ(d.Y, -d.X, 0), a);
            return InTransaction(doc, "Claude MCP: mirror_elements", () =>
            {
                IList<ElementId> created = null;
                if (copy) created = ElementTransformUtils.MirrorElements(doc, ids.ToList(), plane, true);
                else ElementTransformUtils.MirrorElements(doc, ids.ToList(), plane, false);
                return new Dictionary<string, object> { ["mirrored"] = ids.Count, ["copy"] = copy, ["new_ids"] = created == null ? new List<long>() : created.Select(i => i.Value).Take(500).ToList() };
            });
        }

        // ------------------------------------------------------------------ create_ceiling
        private static object CreateCeiling(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            var pts = GetBoundary(p, "boundary", level.Elevation);
            double offset = OptNum(p, "offset_m", 2.5);
            if (offset < 0 || offset > 100) throw new RpcException(400, "offset_m: 0 a 100.");
            ElementId typeId;
            if (OptStr(p, "ceiling_type") != null) typeId = FindNamed<CeilingType>(doc, OptStr(p, "ceiling_type"), "el tipo de cielo raso").Id;
            else
            {
                typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.CeilingType);
                if (typeId == ElementId.InvalidElementId)
                {
                    var any = new FilteredElementCollector(doc).OfClass(typeof(CeilingType)).FirstElement();
                    if (any == null) throw new RpcException(400, "El proyecto no tiene tipos de cielo raso.");
                    typeId = any.Id;
                }
            }
            return InTransaction(doc, "Claude MCP: create_ceiling", () =>
            {
                var loop = new CurveLoop();
                for (int i = 0; i < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                var ceiling = Ceiling.Create(doc, new List<CurveLoop> { loop }, typeId, level.Id);
                ceiling.get_Parameter(BuiltInParameter.CEILING_HEIGHTABOVELEVEL_PARAM)?.Set(offset / FtToM);
                doc.Regenerate();
                return new Dictionary<string, object>
                {
                    ["id"] = ceiling.Id.Value, ["type"] = doc.GetElement(ceiling.GetTypeId())?.Name, ["level"] = level.Name, ["offset_m"] = offset,
                    ["area_m2"] = Math.Round((ceiling.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() ?? 0) * SqFtToSqM, 3),
                };
            });
        }

        // ------------------------------------------------------------------ vanos
        private static object CreateWallOpening(Document doc, JsonElement p)
        {
            var wall = GetElement(doc, GetLong(p, "wall_id")) as Wall ?? throw new RpcException(400, "wall_id no es un muro.");
            var lc = wall.Location as LocationCurve; var ln = lc?.Curve as Line ?? throw new RpcException(400, "Los vanos solo se crean en muros rectos.");
            double w = OptNum(p, "width_m", 0), h = OptNum(p, "height_m", 0), sill = OptNum(p, "sill_m", 0);
            if (w <= 0.05 || h <= 0.05) throw new RpcException(400, "width_m y height_m deben ser mayores que 0.05 m.");
            if (sill < 0) throw new RpcException(400, "sill_m no puede ser negativo.");
            var bb = wall.get_BoundingBox(null) ?? throw new RpcException(400, "El muro no tiene geometria.");
            double zBase = bb.Min.Z, wallH = bb.Max.Z - bb.Min.Z;
            if (sill + h > wallH * FtToM + 0.001) throw new RpcException(400, "El vano (antepecho + alto = " + Math.Round(sill + h, 2) + " m) supera la altura del muro (" + Math.Round(wallH * FtToM, 2) + " m).");
            var c = GetPoint(p, "center", 0);
            var d = ln.Direction;
            var pr = ln.Project(new XYZ(c.X, c.Y, ln.GetEndPoint(0).Z));
            if (pr == null || pr.Distance > 0.3 / FtToM) throw new RpcException(400, "'center' no esta sobre el muro (a mas de 30 cm).");
            double along = pr.XYZPoint.DistanceTo(ln.GetEndPoint(0));     // distancia desde el inicio (en pies)
            if (along - w / FtToM / 2 < -1e-6 || along + w / FtToM / 2 > ln.Length + 1e-6) throw new RpcException(400, "El vano se sale del muro (longitud " + Math.Round(ln.Length * FtToM, 2) + " m).");
            var cp = pr.XYZPoint;
            var p1 = new XYZ(cp.X - d.X * w / FtToM / 2, cp.Y - d.Y * w / FtToM / 2, zBase + sill / FtToM);
            var p2 = new XYZ(cp.X + d.X * w / FtToM / 2, cp.Y + d.Y * w / FtToM / 2, zBase + (sill + h) / FtToM);
            return InTransaction(doc, "Claude MCP: create_wall_opening", () =>
            {
                var op = doc.Create.NewOpening(wall, p1, p2);
                return new Dictionary<string, object> { ["id"] = op.Id.Value, ["wall_id"] = wall.Id.Value, ["width_m"] = w, ["height_m"] = h, ["sill_m"] = sill };
            });
        }

        private static object CreateFloorOpening(Document doc, JsonElement p)
        {
            var host = GetElement(doc, GetLong(p, "host_id"));
            if (!(host is Floor) && !(host is RoofBase) && !(host is Ceiling)) throw new RpcException(400, "host_id debe ser un piso, una cubierta o un cielo raso.");
            var bb = host.get_BoundingBox(null) ?? throw new RpcException(400, "El elemento no tiene geometria.");
            var pts = GetBoundary(p, "boundary", bb.Min.Z);
            return InTransaction(doc, "Claude MCP: create_floor_opening", () =>
            {
                var arr = new CurveArray();
                for (int i = 0; i < pts.Count; i++) arr.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                var op = doc.Create.NewOpening(host, arr, true);
                return new Dictionary<string, object> { ["id"] = op.Id.Value, ["host_id"] = host.Id.Value };
            });
        }

        // ------------------------------------------------------------------ barandal
        private static object CreateRailing(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            if (!p.TryGetProperty("path", out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < 2 || a.GetArrayLength() > 100)
                throw new RpcException(400, "'path' debe ser una lista de 2 a 100 puntos [x, y] en metros.");
            var pts = new List<XYZ>();
            foreach (var e in a.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2 || e[0].ValueKind != JsonValueKind.Number || e[1].ValueKind != JsonValueKind.Number)
                    throw new RpcException(400, "Cada punto de 'path' es [x, y].");
                pts.Add(new XYZ(e[0].GetDouble() / FtToM, e[1].GetDouble() / FtToM, level.Elevation));
            }
            for (int i = 0; i + 1 < pts.Count; i++) if (pts[i].DistanceTo(pts[i + 1]) < 0.05) throw new RpcException(400, "Dos puntos consecutivos de 'path' estan a menos de 5 cm.");
            var typeId = RailingTypeFor(doc, p);
            return InTransaction(doc, "Claude MCP: create_railing", () =>
            {
                var loop = new CurveLoop();
                for (int i = 0; i + 1 < pts.Count; i++) loop.Append(Line.CreateBound(pts[i], pts[i + 1]));
                var rail = Railing.Create(doc, loop, typeId, level.Id);
                return new Dictionary<string, object> { ["id"] = rail.Id.Value, ["type"] = doc.GetElement(rail.GetTypeId())?.Name, ["length_m"] = Math.Round(loop.GetExactLength() * FtToM, 3) };
            });
        }

        private static ElementId RailingTypeFor(Document doc, JsonElement p)
        {
            if (OptStr(p, "railing_type") != null) return FindNamed<RailingType>(doc, OptStr(p, "railing_type"), "el tipo de barandal").Id;
            var typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.StairsRailingType);
            if (typeId != ElementId.InvalidElementId) return typeId;
            var any = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).FirstElement();
            if (any == null) throw new RpcException(400, "El proyecto no tiene tipos de barandal (los barandales son tipos de sistema: no se cargan desde .rfa).");
            return any.Id;
        }

        // Barandales de una escalera con su lado (left/right SUBIENDO). Revit pone dos solo al crear la escalera.
        private static List<object> StairsRails(Document doc, Stairs st)
        {
            var res = new List<object>(); if (st == null) return res;
            var run = st.GetStairsRuns().Select(i => doc.GetElement(i)).OfType<StairsRun>().OrderBy(r => r.BaseElevation).FirstOrDefault(); if (run == null) return res;
            var line = run.GetStairsPath().ToList(); var a = line[0].GetEndPoint(0); var b = line[line.Count - 1].GetEndPoint(1);
            var up = new XYZ(b.X - a.X, b.Y - a.Y, 0).Normalize(); var mid = new XYZ((a.X + b.X) / 2, (a.Y + b.Y) / 2, 0);
            foreach (var id in st.GetAssociatedRailings())
            {
                if (!(doc.GetElement(id) is Railing rail)) continue;
                XYZ near = null; double best = double.MaxValue;
                foreach (var c in rail.GetPath())
                {
                    var p0 = new XYZ(c.GetEndPoint(0).X, c.GetEndPoint(0).Y, 0); var p1 = new XYZ(c.GetEndPoint(1).X, c.GetEndPoint(1).Y, 0);
                    if (p0.DistanceTo(p1) < 0.01) continue;
                    var q = Line.CreateBound(p0, p1).Project(mid).XYZPoint; double d = q.DistanceTo(mid); if (d < best) { best = d; near = q; }
                }
                string at = near == null ? null : up.X * (near.Y - mid.Y) - up.Y * (near.X - mid.X) > 0 ? "left" : "right";
                res.Add(new Dictionary<string, object> { ["id"] = id.Value, ["side"] = at, ["type"] = doc.GetElement(rail.GetTypeId())?.Name });
            }
            return res;
        }

        private static object CreateStairsRailing(Document doc, JsonElement p)
        {
            var st = GetElement(doc, GetLong(p, "stairs_id")) as Stairs ?? throw new RpcException(400, "stairs_id no es una escalera por componentes (create_stairs o create_stairs_path).");
            string side = (OptStr(p, "side") ?? "both").ToLowerInvariant();
            if (side != "both" && side != "left" && side != "right") throw new RpcException(400, "side: both, left o right (subiendo).");
            bool replace = p.TryGetProperty("replace", out var rv) && rv.ValueKind == JsonValueKind.True;
            var had = st.GetAssociatedRailings();
            if (had.Count > 0 && !replace) throw new RpcException(400, "La escalera ya tiene barandal (ids " + string.Join(", ", had.Select(i => i.Value)) + "); usa replace=true para rehacerlo.");
            var typeId = RailingTypeFor(doc, p);
            return InTransaction(doc, "Claude MCP: create_stairs_railing", () =>
            {
                if (had.Count > 0) { doc.Delete(had); doc.Regenerate(); }
                Railing.Create(doc, st.Id, typeId, RailingPlacementPosition.Treads); doc.Regenerate();
                var made = new List<object>(); int omitted = 0;
                foreach (Dictionary<string, object> r in StairsRails(doc, st))
                {
                    if (side != "both" && (string)r["side"] != side) { doc.Delete(new ElementId((long)r["id"])); omitted++; }
                    else made.Add(r);
                }
                if (made.Count == 0) throw new RpcException(500, omitted > 0 ? "Revit no creo ningun barandal en ese lado." : "Revit no pudo poner barandal en esta escalera (pasa si el descanso no esta conectado a los tramos); usa create_railing con una trayectoria.");
                return new Dictionary<string, object> { ["stairs_id"] = st.Id.Value, ["railings"] = made, ["omitted"] = omitted, ["replaced"] = had.Count };
            });
        }

        // ------------------------------------------------------------------ voltear puertas/ventanas
        private static object FlipElement(Document doc, JsonElement p)
        {
            var inst = GetElement(doc, GetLong(p, "element_id")) as FamilyInstance ?? throw new RpcException(400, "element_id no es una instancia de familia (puerta, ventana, mueble...).");
            bool hand = p.TryGetProperty("hand", out var hv) && hv.ValueKind == JsonValueKind.True;
            bool facing = p.TryGetProperty("facing", out var fv) && fv.ValueKind == JsonValueKind.True;
            if (!hand && !facing) throw new RpcException(400, "Indica hand=true (cambiar la mano/bisagra) y/o facing=true (cambiar la cara/lado de apertura).");
            if (hand && !inst.CanFlipHand) throw new RpcException(400, "Esta instancia no se puede voltear de mano.");
            if (facing && !inst.CanFlipFacing) throw new RpcException(400, "Esta instancia no se puede voltear de cara.");
            return InTransaction(doc, "Claude MCP: flip_element", () =>
            {
                if (hand) inst.flipHand();
                if (facing) inst.flipFacing();
                doc.Regenerate();
                return new Dictionary<string, object> { ["id"] = inst.Id.Value, ["hand_flipped"] = inst.HandFlipped, ["facing_flipped"] = inst.FacingFlipped };
            });
        }

        // ------------------------------------------------------------------ muro cortina
        private static object CreateCurtainWall(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            var a = GetPoint(p, "start", level.Elevation); var b = GetPoint(p, "end", level.Elevation);
            if (a.DistanceTo(b) < 0.3 / FtToM) throw new RpcException(400, "El muro cortina es demasiado corto (minimo 30 cm).");
            double h = OptNum(p, "height_m", 3.0);
            if (h < 0.3 || h > 100) throw new RpcException(400, "height_m: 0.3 a 100.");
            int cols = (int)OptNum(p, "columns", 1), rows = (int)OptNum(p, "rows", 1);
            if (cols < 1 || cols > 60 || rows < 1 || rows > 60) throw new RpcException(400, "columns y rows: 1 a 60 (numero de paneles a lo largo y a lo alto).");
            var curtainTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().Where(t => t.Kind == WallKind.Curtain).OrderBy(t => t.Name).ToList();
            if (curtainTypes.Count == 0) throw new RpcException(400, "El proyecto no tiene tipos de muro cortina.");
            WallType type;
            if (OptStr(p, "wall_type") != null)
            {
                type = FindNamed<WallType>(doc, OptStr(p, "wall_type"), "el tipo de muro");
                if (type.Kind != WallKind.Curtain) throw new RpcException(400, "'" + type.Name + "' no es un tipo de muro cortina. Disponibles: " + string.Join(", ", curtainTypes.Select(t => t.Name).Take(15)));
            }
            else type = curtainTypes.FirstOrDefault(t => t.Name == "Curtain Wall") ?? curtainTypes[0];
            return InTransaction(doc, "Claude MCP: create_curtain_wall", () =>
            {
                var wall = Wall.Create(doc, Line.CreateBound(a, b), type.Id, level.Id, h / FtToM, 0, false, false);
                doc.Regenerate();
                var grid = wall.CurtainGrid ?? throw new RpcException(500, "El muro creado no tiene rejilla de muro cortina.");
                var d = (b - a).Normalize(); double len = a.DistanceTo(b); double hf = h / FtToM;
                int before = grid.NumPanels;
                // OJO: en la API, isUGridLine=true crea lineas HORIZONTALES (se ubican por altura) y false las VERTICALES (se ubican a lo largo)
                for (int i = 1; i < cols; i++)
                    if (grid.AddGridLine(false, new XYZ(a.X + d.X * len * i / cols, a.Y + d.Y * len * i / cols, level.Elevation + hf / 2), false) == null)
                        throw new RpcException(500, "Revit no pudo agregar la linea vertical " + i + " de la rejilla.");
                for (int j = 1; j < rows; j++)
                    if (grid.AddGridLine(true, new XYZ((a.X + b.X) / 2, (a.Y + b.Y) / 2, level.Elevation + hf * j / rows), false) == null)
                        throw new RpcException(500, "Revit no pudo agregar la linea horizontal " + j + " de la rejilla.");
                doc.Regenerate();
                return new Dictionary<string, object>
                {
                    ["id"] = wall.Id.Value, ["type"] = type.Name, ["length_m"] = Math.Round(len * FtToM, 3), ["height_m"] = h,
                    ["panels"] = grid.NumPanels, ["vertical_lines"] = grid.NumVLines, ["horizontal_lines"] = grid.NumULines, ["panels_before_grid"] = before,
                };
            });
        }

        // ------------------------------------------------------------------ escalera en L o en U con descanso
        private static object CreateStairsPath(Document doc, JsonElement p)
        {
            var baseL = GetElement(doc, GetLong(p, "base_level_id")) as Level ?? throw new RpcException(400, "base_level_id no es un nivel.");
            var topL = GetElement(doc, GetLong(p, "top_level_id")) as Level ?? throw new RpcException(400, "top_level_id no es un nivel.");
            if (topL.Elevation <= baseL.Elevation + 0.1) throw new RpcException(400, "top_level_id debe estar por encima de base_level_id.");
            double W = OptNum(p, "width_m", 1.2) / FtToM;
            if (W < 0.5 / FtToM || W > 6 / FtToM) throw new RpcException(400, "width_m: 0.5 a 6.");
            if (!p.TryGetProperty("path", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 3 || arr.GetArrayLength() > 4)
                throw new RpcException(400, "'path' debe tener 3 puntos [x, y] (escalera en L: inicio, esquina, fin) o 4 (en U: inicio, esquina 1, esquina 2, fin).");
            var pts = new List<XYZ>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() != 2 || e[0].ValueKind != JsonValueKind.Number || e[1].ValueKind != JsonValueKind.Number)
                    throw new RpcException(400, "Cada punto de 'path' es [x, y].");
                pts.Add(new XYZ(e[0].GetDouble() / FtToM, e[1].GetDouble() / FtToM, baseL.Elevation));
            }
            bool isU = pts.Count == 4;
            XYZ Dir(XYZ f, XYZ t) { var v = new XYZ(t.X - f.X, t.Y - f.Y, 0); if (v.GetLength() < 0.5 / FtToM) throw new RpcException(400, "Dos puntos consecutivos de 'path' estan a menos de 50 cm."); return v.Normalize(); }
            var d1 = Dir(pts[0], pts[1]);
            XYZ d2, start2, gap = XYZ.Zero;
            double L1 = pts[0].DistanceTo(pts[1]) - W / 2, L2;
            if (!isU)
            {
                d2 = Dir(pts[1], pts[2]);
                if (Math.Abs(d1.DotProduct(d2)) > 0.2) throw new RpcException(400, "La esquina de la escalera en L debe ser de unos 90 grados.");
                L2 = pts[1].DistanceTo(pts[2]) - W / 2;
            }
            else
            {
                var mid = new XYZ(pts[2].X - pts[1].X, pts[2].Y - pts[1].Y, 0);
                var dm = Dir(pts[1], pts[2]); d2 = Dir(pts[2], pts[3]);
                if (Math.Abs(dm.DotProduct(d1)) > 0.1) throw new RpcException(400, "En la escalera en U el tramo entre las dos esquinas debe ser perpendicular al primer tramo.");
                if (d2.DotProduct(d1) > -0.95) throw new RpcException(400, "En la escalera en U el ultimo tramo debe regresar paralelo al primero.");
                if (mid.GetLength() < W - 1e-6) throw new RpcException(400, "En la escalera en U la distancia entre los dos tramos (" + Math.Round(mid.GetLength() * FtToM, 2) + " m) debe ser al menos el ancho (" + Math.Round(W * FtToM, 2) + " m).");
                gap = mid; L2 = pts[2].DistanceTo(pts[3]) - W / 2;
            }
            var kind = OptStr(p, "stairs_type") != null ? FindNamed<StairsType>(doc, OptStr(p, "stairs_type"), "el tipo de escalera") : null;
            if (L1 < 0.5 / FtToM || L2 < 0.5 / FtToM) throw new RpcException(400, "Los tramos (descontado el descanso de " + Math.Round(W / 2 * FtToM, 2) + " m por esquina) quedan demasiado cortos.");
            ElementId stairsId = ElementId.InvalidElementId;
            var runsInfo = new List<object>(); int risers = 0, r1 = 0, r2 = 0; double tread = 0; bool autoLanding = false; string landingWhy = "";
            using (var scope = new StairsEditScope(doc, "Claude MCP: create_stairs_path"))
            {
                stairsId = scope.Start(baseL.Id, topL.Id);
                using (var tx = new Transaction(doc, "Claude MCP: create_stairs_path (tramos)"))
                {
                    tx.Start();
                    var st0 = doc.GetElement(stairsId) as Stairs;
                    if (kind != null) { st0.ChangeTypeId(kind.Id); doc.Regenerate(); }
                    int N = st0.DesiredRisersNumber;
                    if (N < 5) throw new RpcException(400, "La altura entre niveles solo da " + N + " contrahuellas; una escalera con descanso necesita al menos 5.");
                    r1 = (int)Math.Round(N * L1 / (L1 + L2)); r1 = Math.Max(2, Math.Min(N - 2, r1)); r2 = N - r1;
                    tread = st0.ActualTreadDepth;
                    double wanted = (L1 + L2) / Math.Max(1, (N - 2));
                    if (wanted > tread && wanted <= 0.4 / FtToM) { try { st0.ActualTreadDepth = wanted; tread = wanted; } catch { } }
                    double len1 = (r1 - 1) * tread + 0.002, len2 = (r2 - 1) * tread + 0.002;
                    double rh = (topL.Elevation - baseL.Elevation) / N, z2 = baseL.Elevation + r1 * rh;   // la 2a rampa arranca a la cota del descanso
                    var a1 = pts[0]; var b1 = a1 + d1 * len1;
                    XYZ a2, b2, side, gp = XYZ.Zero;
                    if (!isU) { side = d2; a2 = b1 + d1 * (W / 2) + d2 * (W / 2); }
                    else { gp = gap - d1 * gap.DotProduct(d1); side = gp.Normalize(); a2 = b1 + gp; }
                    b2 = a2 + d2 * len2;
                    a2 = new XYZ(a2.X, a2.Y, z2); b2 = new XYZ(b2.X, b2.Y, z2);
                    var run1 = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(a1, b1), StairsRunJustification.Center);
                    try { run1.ActualRunWidth = W; } catch { }
                    // El descanso automatico queda conectado a los dos tramos; con el dibujado Revit no puede poner barandales.
                    // En L los tramos se tocan en la esquina y Revit a veces no lo admite: se prueba separando el 2o unos milimetros.
                    foreach (double mm in isU ? new[] { 0.0 } : new[] { 0.0, 2, 10, 25, 50 })
                    {
                        var off = isU ? XYZ.Zero : (d1 + d2) * (mm / 304.8);
                        using (var sub = new SubTransaction(doc))
                        {
                            sub.Start();
                            try
                            {
                                var run = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(a2 + off, b2 + off), StairsRunJustification.Center);
                                try { run.ActualRunWidth = W; } catch { }
                                doc.Regenerate();
                                if (!StairsLanding.CanCreateAutomaticLanding(doc, run1.Id, run.Id)) landingWhy += mm + " mm: no admite; ";
                                else autoLanding = StairsLanding.CreateAutomaticLanding(doc, run1.Id, run.Id).Count > 0;
                            }
                            catch (Exception ex) { autoLanding = false; landingWhy += mm + " mm: " + ex.Message + "; "; }
                            if (autoLanding) sub.Commit(); else sub.RollBack();
                        }
                        if (autoLanding) { a2 += off; b2 += off; break; }
                    }
                    if (!autoLanding)
                    {
                        var run2 = StairsRun.CreateStraightRun(doc, stairsId, Line.CreateBound(a2, b2), StairsRunJustification.Center);
                        try { run2.ActualRunWidth = W; } catch { }
                    }
                    // descanso: rectangulo pegado al final del tramo 1 (y al inicio del 2), de ancho W hacia adelante
                    XYZ Z(XYZ q) => new XYZ(q.X, q.Y, baseL.Elevation);
                    var P1 = Z(b1 - side * (W / 2)); var P2 = isU ? Z(b1 + gp + side * (W / 2)) : Z(b1 + side * (W / 2));
                    var corners = new List<XYZ> { P1, P2, P2 + d1 * W, P1 + d1 * W };
                    double area2 = 0; for (int q = 0; q < 4; q++) { var u = corners[q]; var v = corners[(q + 1) % 4]; area2 += u.X * v.Y - v.X * u.Y; }
                    if (area2 < 0) corners.Reverse();
                    var loop = new CurveLoop();
                    for (int q = 0; q < 4; q++) loop.Append(Line.CreateBound(corners[q], corners[(q + 1) % 4]));
                    if (!autoLanding) StairsLanding.CreateSketchedLanding(doc, stairsId, loop, r1 * rh);
                    Func<XYZ, double[]> m = x => new[] { Math.Round(x.X * FtToM, 3), Math.Round(x.Y * FtToM, 3) };
                    runsInfo.Add(new Dictionary<string, object> { ["start"] = m(a1), ["end"] = m(b1), ["risers"] = r1 });
                    runsInfo.Add(new Dictionary<string, object> { ["start"] = m(a2), ["end"] = m(b2), ["risers"] = r2 });
                    tx.Commit();
                }
                scope.Commit(new QuietFailures());
            }
            var st = doc.GetElement(stairsId) as Stairs;
            risers = st?.ActualRisersNumber ?? 0;
            return new Dictionary<string, object>
            {
                ["id"] = stairsId.Value, ["type"] = doc.GetElement(st?.GetTypeId() ?? ElementId.InvalidElementId)?.Name, ["shape"] = isU ? "U" : "L", ["risers"] = risers, ["riser_mm"] = st != null ? Math.Round(st.ActualRiserHeight * 304.8, 1) : 0,
                ["tread_mm"] = Math.Round(tread * 304.8, 1), ["runs"] = runsInfo, ["landings"] = 1, ["landing_kind"] = autoLanding ? "automatico" : "dibujado", ["landing_note"] = autoLanding ? null : "Revit no conecto el descanso a los tramos, asi que no pone barandales en esta escalera. " + landingWhy.Trim(), ["railings"] = StairsRails(doc, st),
                ["note"] = "El numero de contrahuellas lo fija Revit por la altura; los tramos se reparten en proporcion a su longitud y se ajustan a multiplos de huella (ver 'runs' para las coordenadas reales). El descanso mide el ancho de la escalera.",
            };
        }
    }
}
