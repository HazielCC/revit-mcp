// RevitMcp: laminas con cajetin, tablas de planificacion (schedules), alzados y cotas.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static ElementId TitleBlockId(Document doc, string name)
        {
            var all = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsElementType().Cast<FamilySymbol>().ToList();
            if (all.Count == 0)
                throw new RpcException(400, "El proyecto no tiene cajetines cargados. Carga uno con load_family (hay en C:\\ProgramData\\Autodesk\\RVT 2025\\Libraries\\...\\Titleblocks).");
            var hit = all.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(s.FamilyName + ": " + s.Name, name, StringComparison.OrdinalIgnoreCase))
                      ?? all.FirstOrDefault(s => (s.FamilyName + " " + s.Name).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            if (hit == null) throw new RpcException(400, "No existe el cajetin '" + name + "'. Disponibles: " + string.Join(", ", all.Select(s => s.FamilyName + ": " + s.Name).Take(15)));
            return hit.Id;
        }

        // ---------------------------------------------------------------- tablas de planificacion
        private static IList<SchedulableField> Schedulable(Document doc, ViewSchedule vs) => vs.Definition.GetSchedulableFields();

        private static object ListScheduleFields(Document doc, JsonElement p)
        {
            var bic = ResolveCategory(GetString(p, "category"));
            ViewSchedule tmp = null;
            // los campos dependen de la categoria; se consultan con una tabla temporal que se revierte
            using (var tx = new Transaction(doc, "Claude MCP: list_schedule_fields (temporal)"))
            {
                tx.Start();
                try
                {
                    tmp = ViewSchedule.CreateSchedule(doc, new ElementId(bic));
                    var names = Schedulable(doc, tmp).Select(f => f.GetName(doc)).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().OrderBy(n => n).ToList();
                    return new Dictionary<string, object> { ["category"] = GetString(p, "category"), ["count"] = names.Count, ["fields"] = names };
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new RpcException(400, "Esa categoria no admite tablas de planificacion."); }
                finally { tx.RollBack(); }
            }
        }

        private static object CreateSchedule(Document doc, JsonElement p)
        {
            var bic = ResolveCategory(GetString(p, "category"));
            string name = OptStr(p, "name");
            if (name != null && new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una vista llamada '" + name + "'.");
            if (!p.TryGetProperty("fields", out var fl) || fl.ValueKind != JsonValueKind.Array || fl.GetArrayLength() == 0 || fl.GetArrayLength() > 30)
                throw new RpcException(400, "'fields' debe ser una lista de 1 a 30 nombres de campo (ver list_schedule_fields).");
            var wanted = fl.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : throw new RpcException(400, "Cada campo debe ser texto.")).ToList();
            string sortBy = OptStr(p, "sort_by");
            bool itemized = !(p.TryGetProperty("itemized", out var it) && it.ValueKind == JsonValueKind.False);
            var heads = p.TryGetProperty("headings", out var hv) && hv.ValueKind == JsonValueKind.Array ? hv.EnumerateArray().Select(x => x.GetString()).ToList() : null;
            var widths = p.TryGetProperty("widths_mm", out var wv) && wv.ValueKind == JsonValueKind.Array ? wv.EnumerateArray().Select(x => x.GetDouble()).ToList() : null;
            if (heads != null && heads.Count != wanted.Count || widths != null && widths.Count != wanted.Count) throw new RpcException(400, "'headings' y 'widths_mm' deben traer un valor por campo.");
            var totals = p.TryGetProperty("totals", out var tv) && tv.ValueKind == JsonValueKind.Array ? tv.EnumerateArray().Select(x => x.GetString()).ToList() : new List<string>();
            double tmm = OptNum(p, "text_mm", 0); bool noTitle = p.TryGetProperty("show_title", out var sv) && sv.ValueKind == JsonValueKind.False;
            var filters = new List<(string field, string op, string value)>();
            if (p.TryGetProperty("filters", out var ff) && ff.ValueKind == JsonValueKind.Array)
            {
                if (ff.GetArrayLength() > 8) throw new RpcException(400, "Maximo 8 filtros.");
                foreach (var f in ff.EnumerateArray())
                {
                    var fn = Txt(f, "field"); var op = Txt(f, "op") ?? "equal"; var val = f.TryGetProperty("value", out var vv) ? (vv.ValueKind == JsonValueKind.String ? vv.GetString() : vv.ToString()) : null;
                    if (fn == null || val == null) throw new RpcException(400, "Cada filtro necesita 'field' y 'value'.");
                    filters.Add((fn, op, val));
                }
            }
            return InTransaction(doc, "Claude MCP: create_schedule", () =>
            {
                ViewSchedule vs;
                try { vs = ViewSchedule.CreateSchedule(doc, new ElementId(bic)); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new RpcException(400, "Esa categoria no admite tablas de planificacion."); }
                if (name != null) vs.Name = name;
                var def = vs.Definition;
                var avail = def.GetSchedulableFields();
                var added = new Dictionary<string, ScheduleFieldId>(StringComparer.OrdinalIgnoreCase);
                foreach (var w in wanted)
                {
                    var sf = avail.FirstOrDefault(f => string.Equals(f.GetName(doc), w, StringComparison.OrdinalIgnoreCase));
                    if (sf == null)
                        throw new RpcException(400, "Campo desconocido '" + w + "'. Algunos disponibles: " + string.Join(", ", avail.Select(f => f.GetName(doc)).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().Take(25)));
                    added[w] = def.AddField(sf).FieldId;
                }
                def.IsItemized = itemized;
                if (sortBy != null)
                {
                    if (!added.TryGetValue(sortBy, out var sid)) throw new RpcException(400, "sort_by debe ser uno de los campos de la tabla.");
                    def.AddSortGroupField(new ScheduleSortGroupField(sid, ScheduleSortOrder.Ascending));
                }
                foreach (var (field, op, value) in filters)
                {
                    if (!added.TryGetValue(field, out var fid)) throw new RpcException(400, "El filtro usa un campo que no esta en la tabla: " + field);
                    ScheduleFilterType ft;
                    switch (op.ToLowerInvariant())
                    {
                        case "equal": ft = ScheduleFilterType.Equal; break;
                        case "not_equal": ft = ScheduleFilterType.NotEqual; break;
                        case "contains": ft = ScheduleFilterType.Contains; break;
                        case "not_contains": ft = ScheduleFilterType.NotContains; break;
                        case "begins_with": ft = ScheduleFilterType.BeginsWith; break;
                        case "ends_with": ft = ScheduleFilterType.EndsWith; break;
                        default: throw new RpcException(400, "op de filtro: equal, not_equal, contains, not_contains, begins_with, ends_with.");
                    }
                    def.AddFilter(new ScheduleFilter(fid, ft, value));
                }
                for (int i = 0; i < wanted.Count; i++)
                {
                    var f = def.GetField(added[wanted[i]]);
                    if (heads != null && !string.IsNullOrWhiteSpace(heads[i])) f.ColumnHeading = heads[i];
                    if (widths != null) { f.GridColumnWidth = widths[i] / 304.8; f.SheetColumnWidth = widths[i] / 304.8; }
                    if (p.TryGetProperty("metric_decimals", out var md))
                    {
                        var spec = f.GetSpecTypeId(); bool len = spec == SpecTypeId.Length, area = spec == SpecTypeId.Area;
                        if (len || area)
                        {
                            var fo = new FormatOptions(len ? UnitTypeId.Meters : UnitTypeId.SquareMeters) { Accuracy = Math.Pow(10, -md.GetInt32()) };
                            fo.SetSymbolTypeId(len ? SymbolTypeId.Meter : SymbolTypeId.MSup2); f.SetFormatOptions(fo);
                        }
                    }
                    if (totals.Contains(wanted[i], StringComparer.OrdinalIgnoreCase))
                    {
                        if (!f.CanTotal()) throw new RpcException(400, "El campo '" + wanted[i] + "' no se puede sumar.");
                        f.DisplayType = ScheduleFieldDisplayType.Totals; def.ShowGrandTotal = true; def.ShowGrandTotalTitle = true; def.GrandTotalTitle = "Total";
                    }
                }
                foreach (var w in totals) if (!wanted.Contains(w, StringComparer.OrdinalIgnoreCase)) throw new RpcException(400, "totals: '" + w + "' no esta en 'fields'.");
                if (tmm > 0)
                {
                    var tb = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
                    vs.BodyTextTypeId = TextTypeFor(doc, tb, tmm, false); vs.HeaderTextTypeId = TextTypeFor(doc, tb, tmm, true); vs.TitleTextTypeId = TextTypeFor(doc, tb, Math.Round(tmm * 1.25, 2), true);
                }
                if (noTitle) def.ShowTitle = false;
                doc.Regenerate();
                var body = vs.GetTableData().GetSectionData(SectionType.Body);
                return new Dictionary<string, object>
                {
                    ["id"] = vs.Id.Value, ["name"] = vs.Name, ["fields"] = wanted, ["rows"] = body.NumberOfRows, ["columns"] = body.NumberOfColumns,
                    ["note"] = "Leela con get_schedule_data o colocala en una lamina con place_view_on_sheet.",
                };
            });
        }

        private static object GetScheduleData(Document doc, JsonElement p)
        {
            var vs = GetElement(doc, GetLong(p, "view_id")) as ViewSchedule ?? throw new RpcException(400, "view_id no es una tabla de planificacion (list_views).");
            int limit = Math.Min(Limit(p), 200);
            var td = vs.GetTableData();
            List<List<string>> Section(SectionType st, int max)
            {
                var sd = td.GetSectionData(st); var rows = new List<List<string>>();
                for (int r = 0; r < sd.NumberOfRows && rows.Count < max; r++)
                {
                    var row = new List<string>();
                    for (int c = 0; c < sd.NumberOfColumns; c++) row.Add(vs.GetCellText(st, r, c));
                    rows.Add(row);
                }
                return rows;
            }
            var body = td.GetSectionData(SectionType.Body);
            return new Dictionary<string, object>
            {
                ["name"] = vs.Name, ["total_rows"] = body.NumberOfRows, ["returned"] = Math.Min(body.NumberOfRows, limit),
                ["header"] = Section(SectionType.Header, 5), ["rows"] = Section(SectionType.Body, limit),
            };
        }

        // ---------------------------------------------------------------- alzados
        private static object CreateElevation(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level ?? throw new RpcException(400, "level_id no es un nivel.");
            var plan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == level.Id)
                ?? throw new RpcException(400, "Ese nivel no tiene vista de planta (los alzados se crean desde una planta).");
            var pt = GetPoint(p, "point", level.Elevation);
            int count = (int)OptNum(p, "count", 4);
            if (count < 1 || count > 4) throw new RpcException(400, "count debe ser 1 a 4.");
            int scale = (int)OptNum(p, "scale", 50);
            if (scale < 1 || scale > 5000) throw new RpcException(400, "scale fuera de rango (ej. 50 = 1:50).");
            string prefix = OptStr(p, "name_prefix");
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(t => t.ViewFamily == ViewFamily.Elevation)
                ?? throw new RpcException(400, "El proyecto no tiene un tipo de vista de alzado.");
            return InTransaction(doc, "Claude MCP: create_elevation", () =>
            {
                var marker = ElevationMarker.CreateElevationMarker(doc, vft.Id, pt, scale);
                var views = new List<object>();
                for (int i = 0; i < count; i++)
                {
                    var v = marker.CreateElevation(doc, plan.Id, i);
                    if (prefix != null) { try { v.Name = prefix + " " + (i + 1); } catch (Autodesk.Revit.Exceptions.ArgumentException) { } }
                    views.Add(new Dictionary<string, object> { ["id"] = v.Id.Value, ["name"] = v.Name });
                }
                return new Dictionary<string, object> { ["id"] = marker.Id.Value, ["views"] = views, ["plan"] = plan.Name };
            });
        }

        // ---------------------------------------------------------------- cotas entre dos muros paralelos
        private static PlanarFace SideFaceToward(Document doc, Wall w, XYZ toward, out Reference faceRef)
        {
            var refs = HostObjectUtils.GetSideFaces(w, ShellLayerType.Exterior).Concat(HostObjectUtils.GetSideFaces(w, ShellLayerType.Interior)).ToList();
            return NearestFace(doc, refs, toward, out faceRef);
        }

        private static object CreateDimension(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (!(view is ViewPlan)) throw new RpcException(400, "Las cotas se crean en una vista de planta (list_views).");
            var e0a = GetElement(doc, GetLong(p, "element_a")); var e0b = GetElement(doc, GetLong(p, "element_b"));
            if (e0a is Grid g1 && e0b is Grid g2) return DimensionGrids(doc, (ViewPlan)view, g1, g2, OptNum(p, "offset_m", 0.5) / FtToM);
            var wa = e0a as Wall; var wb = e0b as Wall;
            if (wa == null || wb == null) throw new RpcException(400, "element_a y element_b deben ser dos muros rectos paralelos o dos rejillas paralelas.");
            var la = (wa.Location as LocationCurve)?.Curve as Line; var lb = (wb.Location as LocationCurve)?.Curve as Line;
            if (la == null || lb == null) throw new RpcException(400, "Solo muros rectos.");
            if (Math.Abs(la.Direction.CrossProduct(lb.Direction).GetLength()) > 1e-3) throw new RpcException(400, "Los muros no son paralelos.");
            double z = (view as ViewPlan).GenLevel?.Elevation ?? 0;
            double off = OptNum(p, "offset_m", 0.5) / FtToM;
            var ma = la.Evaluate(0.5, true); var mb = lb.Evaluate(0.5, true);
            var cA = new XYZ(ma.X, ma.Y, z + 1); var cB = new XYZ(mb.X, mb.Y, z + 1);
            return InTransaction(doc, "Claude MCP: create_dimension", () =>
            {
                Reference ra, rb;
                var fa = SideFaceToward(doc, wa, cB, out ra); var fb = SideFaceToward(doc, wb, cA, out rb);
                if (fa == null || fb == null) throw new RpcException(400, "No se encontraron caras de los muros para acotar.");
                var normal = fa.FaceNormal.Normalize(); var along = la.Direction;
                var pA = fa.Project(cB).XYZPoint; var pB = fb.Project(pA).XYZPoint;
                var shift = along * off;
                var line = Line.CreateBound(new XYZ(pA.X, pA.Y, z) + shift, new XYZ(pB.X, pB.Y, z) + shift);
                var arr = new ReferenceArray(); arr.Append(ra); arr.Append(rb);
                var dim = doc.Create.NewDimension(view, line, arr);
                doc.Regenerate();
                return new Dictionary<string, object> { ["id"] = dim.Id.Value, ["value_m"] = Math.Round((dim.Value ?? 0) * FtToM, 4), ["text"] = dim.ValueString };
            });
        }
    }
}
