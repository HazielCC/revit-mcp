// RevitMcp: documentacion y tipos. list_types, place_view_on_sheet, create_section, tag_elements, measure_distance,
// export_quantities_csv.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static object ListTypes(Document doc, JsonElement p)
        {
            var bic = ResolveCategory(GetString(p, "category"));
            string contains = OptStr(p, "name_contains");
            int limit = Limit(p), total = 0;
            var items = new List<object>();
            foreach (var t in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsElementType().Cast<ElementType>().OrderBy(x => x.FamilyName).ThenBy(x => x.Name))
            {
                if (contains != null && (t.Name + " " + t.FamilyName).IndexOf(contains, StringComparison.OrdinalIgnoreCase) < 0) continue;
                total++;
                if (items.Count < limit) items.Add(new Dictionary<string, object> { ["id"] = t.Id.Value, ["name"] = t.Name, ["family"] = t.FamilyName });
            }
            return new Dictionary<string, object>
            {
                ["total"] = total, ["returned"] = items.Count, ["types"] = items,
                ["note"] = "Los parametros de tipo se leen con get_element_parameters y se cambian con set_parameter usando el id del tipo (afecta a TODAS las instancias).",
            };
        }

        private static object PlaceViewOnSheet(Document doc, JsonElement p)
        {
            var sheet = GetElement(doc, GetLong(p, "sheet_id")) as ViewSheet ?? throw new RpcException(400, "sheet_id no es una lamina (list_sheets).");
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista (list_views).");
            if (view is ViewSheet || view.IsTemplate) throw new RpcException(400, "Esa vista no se puede colocar en una lamina.");
            if (view is ViewSchedule vsch)
            {
                if (new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>().Any(x => x.ScheduleId == vsch.Id && x.OwnerViewId == sheet.Id))
                    throw new RpcException(409, "Esa tabla ya esta en esa lamina.");
                double su = 0.3, sv = 0.7;
                if (p.TryGetProperty("point_mm", out var spm) && spm.ValueKind == JsonValueKind.Array && spm.GetArrayLength() == 2 && spm[0].ValueKind == JsonValueKind.Number && spm[1].ValueKind == JsonValueKind.Number)
                { var so = sheet.Outline; su = so.Min.U + spm[0].GetDouble() / 304.8; sv = so.Min.V + spm[1].GetDouble() / 304.8; }
                return InTransaction(doc, "Claude MCP: place_view_on_sheet", () =>
                {
                    var inst = ScheduleSheetInstance.Create(doc, sheet.Id, vsch.Id, new XYZ(su, sv, 0));
                    return new Dictionary<string, object> { ["id"] = inst.Id.Value, ["sheet"] = sheet.SheetNumber, ["view"] = vsch.Name, ["kind"] = "tabla" };
                });
            }
            string turn = OptStr(p, "rotation") ?? "none";
            if (view is Autodesk.Revit.DB.Electrical.PanelScheduleView)
            {
                double pu = .3, pv = .7;
                if (p.TryGetProperty("point_mm", out var ppm) && ppm.ValueKind == JsonValueKind.Array && ppm.GetArrayLength() == 2 && ppm[0].ValueKind == JsonValueKind.Number && ppm[1].ValueKind == JsonValueKind.Number)
                { var so = sheet.Outline; pu = so.Min.U + ppm[0].GetDouble() / 304.8; pv = so.Min.V + ppm[1].GetDouble() / 304.8; }
                return InTransaction(doc, "Claude MCP: place_view_on_sheet", () =>
                {
                    var inst = Autodesk.Revit.DB.Electrical.PanelScheduleSheetInstance.Create(doc, view.Id, sheet);
                    inst.Origin = new XYZ(pu, pv, 0);
                    doc.Regenerate();
                    var bb = inst.get_BoundingBox(sheet);
                    return new Dictionary<string, object> { ["id"] = inst.Id.Value, ["sheet"] = sheet.SheetNumber, ["view"] = view.Name, ["kind"] = "cuadro de tablero",
                        ["size_mm"] = bb == null ? null : new[] { Math.Round((bb.Max.X - bb.Min.X) * 304.8), Math.Round((bb.Max.Y - bb.Min.Y) * 304.8) } };
                });
            }
            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, view.Id))
                throw new RpcException(409, "La vista '" + view.Name + "' no se puede colocar: ya esta en una lamina o su tipo no lo permite (las tablas se colocan distinto).");
            var o = sheet.Outline;
            bool noTitleBlock = (o.Max.U - o.Min.U) < 1e-6 || (o.Max.V - o.Min.V) < 1e-6;   // lamina sin cajetin: sin contorno
            double u, v;
            bool hasPt = p.TryGetProperty("point_mm", out var pm) && pm.ValueKind == JsonValueKind.Array && pm.GetArrayLength() == 2 &&
                         pm[0].ValueKind == JsonValueKind.Number && pm[1].ValueKind == JsonValueKind.Number;
            if (noTitleBlock)
            {
                // sin cajetin no hay limites: se usa el origen de la lamina; por defecto el centro de una A3 horizontal
                u = (hasPt ? pm[0].GetDouble() : 210) / 304.8; v = (hasPt ? pm[1].GetDouble() : 148) / 304.8;
            }
            else
            {
                u = (o.Min.U + o.Max.U) / 2; v = (o.Min.V + o.Max.V) / 2;
                if (hasPt)
                {
                    u = o.Min.U + pm[0].GetDouble() / 304.8; v = o.Min.V + pm[1].GetDouble() / 304.8;
                    if (u > o.Max.U || v > o.Max.V || u < o.Min.U || v < o.Min.V)
                        throw new RpcException(400, "point_mm cae fuera de la lamina (" + Math.Round((o.Max.U - o.Min.U) * 304.8) + " x " + Math.Round((o.Max.V - o.Min.V) * 304.8) + " mm).");
                }
            }
            return InTransaction(doc, "Claude MCP: place_view_on_sheet", () =>
            {
                var vp = Viewport.Create(doc, sheet.Id, view.Id, new XYZ(u, v, 0));
                doc.Regenerate();
                if (turn != "none")
                {
                    vp.Rotation = turn == "clockwise" ? ViewportRotation.Clockwise : ViewportRotation.Counterclockwise;
                    doc.Regenerate();
                    vp.SetBoxCenter(new XYZ(u, v, 0));   // al girar, Revit puede mover el centro
                    doc.Regenerate();
                }
                if (p.TryGetProperty("show_title", out var st) && st.ValueKind == JsonValueKind.False)
                {
                    const string plain = "MCP sin titulo";
                    var et = new FilteredElementCollector(doc).OfClass(typeof(ElementType)).Cast<ElementType>().FirstOrDefault(x => x.Name == plain && vp.GetValidTypes().Contains(x.Id));
                    if (et == null)
                    {
                        et = ((ElementType)doc.GetElement(vp.GetTypeId())).Duplicate(plain);
                        et.get_Parameter(BuiltInParameter.VIEWPORT_ATTR_SHOW_LABEL)?.Set(0);
                    }
                    vp.ChangeTypeId(et.Id); doc.Regenerate();
                    vp.SetBoxCenter(new XYZ(u, v, 0)); doc.Regenerate();
                }
                var ol = vp.GetBoxOutline();
                return new Dictionary<string, object>
                {
                    ["id"] = vp.Id.Value, ["sheet"] = sheet.SheetNumber, ["view"] = view.Name,
                    ["note"] = noTitleBlock ? "La lamina no tiene cajetin: point_mm se mide desde su origen." : null,
                    ["size_mm"] = new[] { Math.Round((ol.MaximumPoint.X - ol.MinimumPoint.X) * 304.8), Math.Round((ol.MaximumPoint.Y - ol.MinimumPoint.Y) * 304.8) },
                };
            });
        }

        private static object CreateSection(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            var a = GetPoint(p, "start", 0); var b = GetPoint(p, "end", 0);
            double len = a.DistanceTo(b);
            if (len < 0.1) throw new RpcException(400, "La seccion es demasiado corta.");
            double h = OptNum(p, "height_m", 3.5) / FtToM, depth = OptNum(p, "depth_m", 3.0) / FtToM, baseZ = level.Elevation + OptNum(p, "base_m", -0.3) / FtToM;
            if (h <= 0 || depth <= 0) throw new RpcException(400, "height_m y depth_m deben ser positivos.");
            string name = OptStr(p, "name");
            if (name != null && new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una vista llamada '" + name + "'.");
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(t => t.ViewFamily == ViewFamily.Section)
                ?? throw new RpcException(400, "El proyecto no tiene un tipo de vista de seccion.");
            int scale = (int)OptNum(p, "scale", 0);
            if (p.TryGetProperty("scale", out _) && (scale < 1 || scale > 5000)) throw new RpcException(400, "scale debe estar entre 1 y 5000 (1:scale).");
            ViewDetailLevel? dl = null;
            switch ((OptStr(p, "detail_level") ?? "").ToLowerInvariant())
            {
                case "": break;
                case "coarse": dl = ViewDetailLevel.Coarse; break;
                case "medium": dl = ViewDetailLevel.Medium; break;
                case "fine": dl = ViewDetailLevel.Fine; break;
                default: throw new RpcException(400, "detail_level: coarse, medium o fine.");
            }
            DisplayStyle? ds = null;
            switch ((OptStr(p, "style") ?? "").ToLowerInvariant())
            {
                case "": break;
                case "wireframe": ds = DisplayStyle.Wireframe; break;
                case "hidden_line": ds = DisplayStyle.HLR; break;
                case "shaded": ds = DisplayStyle.Shading; break;
                case "consistent_colors": ds = DisplayStyle.FlatColors; break;
                case "realistic": ds = DisplayStyle.Realistic; break;
                default: throw new RpcException(400, "style: wireframe, hidden_line, shaded, consistent_colors o realistic.");
            }
            var dir = (b - a).Normalize();
            var left = XYZ.BasisZ.CrossProduct(dir);          // normal hacia la IZQUIERDA de start->end
            // El plano de corte queda en Origin + Min.Z*BasisZ: con BasisZ = izquierda, el origen va 'depth' hacia la izquierda
            // para que el plano caiga exactamente sobre la linea start->end y la vista mire hacia la izquierda.
            var tr = Transform.Identity;
            tr.Origin = new XYZ((a.X + b.X) / 2, (a.Y + b.Y) / 2, baseZ + h / 2) + left * depth;
            tr.BasisX = -dir; tr.BasisY = XYZ.BasisZ; tr.BasisZ = left;
            var box = new BoundingBoxXYZ { Transform = tr, Min = new XYZ(-len / 2, -h / 2, -depth), Max = new XYZ(len / 2, h / 2, 0) };
            return InTransaction(doc, "Claude MCP: create_section", () =>
            {
                var vs = ViewSection.CreateSection(doc, vft.Id, box);
                if (name != null) vs.Name = name;
                if (scale > 0) vs.Scale = scale;
                if (dl != null) vs.DetailLevel = dl.Value;
                if (ds != null) vs.DisplayStyle = ds.Value;
                return new Dictionary<string, object>
                {
                    ["id"] = vs.Id.Value, ["name"] = vs.Name, ["scale"] = "1:" + vs.Scale, ["detail_level"] = vs.DetailLevel.ToString(),
                    ["note"] = "La seccion mira hacia la IZQUIERDA del sentido start->end. Usa export_view_image para verla.",
                };
            });
        }

        private static object TagElements(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            var ids = GetIds(p, "element_ids", 100);
            List<double[]> at = null;
            if (p.TryGetProperty("points", out var tp) && tp.ValueKind == JsonValueKind.Array)
            {
                at = tp.EnumerateArray().Select(q => NumList(q, "points", q.ValueKind == JsonValueKind.Array && q.GetArrayLength() == 3 ? 3 : 2)).ToList();
                if (at.Count != ids.Count) throw new RpcException(400, "'points' debe traer un punto por elemento.");
            }
            string tname = OptStr(p, "tag_type");
            void Place(IndependentTag it, SpatialElementTag st, int n)
            {
                if (tname != null)
                {
                    var own = (Element)it ?? st; var cat = own.Category.BuiltInCategory;
                    var opts = new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsElementType().Cast<ElementType>().ToList();
                    var hit = opts.FirstOrDefault(x => string.Equals(x.Name, tname, StringComparison.OrdinalIgnoreCase)) ?? opts.FirstOrDefault(x => (x.FamilyName + " " + x.Name).IndexOf(tname, StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? throw new RpcException(400, "No hay una etiqueta '" + tname + "'. Disponibles: " + string.Join(", ", opts.Select(x => x.FamilyName + ": " + x.Name)));
                    own.ChangeTypeId(hit.Id);
                }
                if (at == null) return;
                var q = at[n]; var now = it != null ? it.TagHeadPosition : st.TagHeadPosition;
                double z = now.Z;       // la etiqueta debe quedar dentro del espacio: en niveles altos la que devuelve Revit no sirve
                if (st is RoomTag rtag && rtag.Room?.Location is LocationPoint rloc) z = rloc.Point.Z + 0.5 / FtToM;     // medio metro arriba: libra el firme si esta sobre el nivel
                var to = new XYZ(q[0] / FtToM, q[1] / FtToM, q.Length == 3 ? q[2] / FtToM : z);
                if (it != null) it.TagHeadPosition = to; else st.TagHeadPosition = to;
            }
            var tagged = new List<long>(); var skipped = new List<object>();
            return InTransaction(doc, "Claude MCP: tag_elements", () =>
            {
                int k = -1; var tags = new List<long>();
                foreach (var id in ids)
                {
                    k++;
                    var el = doc.GetElement(new ElementId(id));
                    if (el == null) { skipped.Add(new Dictionary<string, object> { ["id"] = id, ["reason"] = "no existe" }); continue; }
                    try
                    {
                        var bb = el.get_BoundingBox(view) ?? el.get_BoundingBox(null);
                        if (bb == null) throw new InvalidOperationException("sin geometria en esa vista");
                        var c = (bb.Min + bb.Max) / 2;
                        if (el is Room room)
                        {
                            if (room.Location is LocationPoint rl) c = rl.Point;      // el centro de la caja puede quedar fuera del espacio (y la API lo rechaza)
                            var rt = doc.Create.NewRoomTag(new LinkElementId(room.Id), new UV(c.X, c.Y), view.Id); Place(null, rt, k); tags.Add(rt.Id.Value);
                        }
                        else
                        {
                            var it = IndependentTag.Create(doc, view.Id, new Reference(el), false, TagMode.TM_ADDBY_CATEGORY, TagOrientationType(), c); Place(it, null, k); tags.Add(it.Id.Value);
                        }
                        tagged.Add(id);
                    }
                    catch (Exception ex) when (!(ex is RpcException))
                    {
                        skipped.Add(new Dictionary<string, object> { ["id"] = id, ["category"] = el.Category?.Name,
                            ["reason"] = ex.Message.Split('\n')[0] + " (puede faltar la familia de etiqueta de esa categoria; cargala con load_family)" });
                    }
                }
                if (tagged.Count == 0) throw new RpcException(400, "No se etiqueto ningun elemento: " + string.Join(" | ", skipped.Select(s => ((Dictionary<string, object>)s)["reason"])));
                return new Dictionary<string, object> { ["tagged"] = tagged, ["tag_ids"] = tags, ["skipped"] = skipped };
            });
        }

        private static TagOrientation TagOrientationType() { return TagOrientation.Horizontal; }

        private static object MeasureDistance(Document doc, JsonElement p)
        {
            var a = GetElement(doc, GetLong(p, "element_a")); var b = GetElement(doc, GetLong(p, "element_b"));
            var ba = a.get_BoundingBox(null); var bb = b.get_BoundingBox(null);
            if (ba == null || bb == null) throw new RpcException(400, "Alguno de los elementos no tiene geometria medible.");
            double Gap(double minA, double maxA, double minB, double maxB) => Math.Max(0, Math.Max(minB - maxA, minA - maxB));
            double gx = Gap(ba.Min.X, ba.Max.X, bb.Min.X, bb.Max.X), gy = Gap(ba.Min.Y, ba.Max.Y, bb.Min.Y, bb.Max.Y), gz = Gap(ba.Min.Z, ba.Max.Z, bb.Min.Z, bb.Max.Z);
            var ca = (ba.Min + ba.Max) / 2; var cb = (bb.Min + bb.Max) / 2;
            double R(double v) => Math.Round(v * FtToM, 3);
            var res = new Dictionary<string, object>
            {
                ["a"] = El(a), ["b"] = El(b),
                ["bbox_gap_m"] = R(Math.Sqrt(gx * gx + gy * gy + gz * gz)),
                ["gap_xyz_m"] = new[] { R(gx), R(gy), R(gz) },
                ["horizontal_gap_m"] = R(Math.Sqrt(gx * gx + gy * gy)),
                ["center_distance_m"] = R(ca.DistanceTo(cb)),
                ["center_delta_m"] = new[] { R(cb.X - ca.X), R(cb.Y - ca.Y), R(cb.Z - ca.Z) },
                ["note"] = "Distancias entre cuadros envolventes (aprox. para elementos inclinados); gap 0 = se tocan o se solapan.",
            };
            if (a.Location is LocationCurve la && b.Location is LocationCurve lb)
            {
                double best = double.MaxValue;
                for (int i = 0; i <= 40; i++)
                {
                    var pt = la.Curve.Evaluate(i / 40.0, true);
                    var pr = lb.Curve.Project(pt);
                    if (pr != null && pr.Distance < best) best = pr.Distance;
                }
                if (best < double.MaxValue) res["axis_distance_m"] = R(best);
            }
            return res;
        }

        private static object ExportQuantitiesCsv(Document doc, JsonElement p)
        {
            var q = (Dictionary<string, object>)GetQuantities(doc, p);
            string path = OptStr(p, "path");
            if (path != null) path = RequirePath(p, "path", ".csv");
            else
            {
                var dir = Path.Combine(Log.Dir, "exports"); Directory.CreateDirectory(dir);
                path = Path.Combine(dir, "cantidades_" + Regex.Replace(GetString(p, "category"), "[^A-Za-z0-9_-]", "") + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
            }
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new RpcException(400, "No existe la carpeta: " + Path.GetDirectoryName(path));
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + path);
            var sb = new StringBuilder();
            string Esc(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
            string N(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);
            sb.AppendLine("grupo;cantidad;area_m2;volumen_m3;longitud_m");
            foreach (var g in (List<Dictionary<string, object>>)q["groups"])
                sb.AppendLine(string.Join(";", Esc((string)g["group"]), g["count"], N((double)g["area_m2"]), N((double)g["volume_m3"]), N((double)g["length_m"])));
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return new Dictionary<string, object> { ["path"] = path, ["rows"] = ((List<Dictionary<string, object>>)q["groups"]).Count, ["total_elements"] = q["total_elements"],
                ["note"] = "CSV con ';' y UTF-8 (abre bien en Excel en espanol)." };
        }
    }
}
