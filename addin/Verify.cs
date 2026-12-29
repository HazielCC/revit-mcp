// RevitMcp: verificacion (punto 4: verify_elements, dry_run en Dispatch) y comparacion de versiones (punto 5: snapshot_model / compare_snapshots).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static object VerifyElements(Document doc, JsonElement p)
        {
            var ids = GetIds(p, "element_ids", 500);
            var warn = new Dictionary<long, int>();
            try { foreach (var w in doc.GetWarnings()) foreach (var i in w.GetFailingElements()) warn[i.Value] = warn.TryGetValue(i.Value, out var n) ? n + 1 : 1; } catch { }
            var results = new List<object>(); int bad = 0;
            foreach (var id in ids)
            {
                var problems = new List<string>();
                var el = doc.GetElement(new ElementId(id));
                string cat = null, type = null;
                if (el == null) problems.Add("no existe (fue borrado o el id es incorrecto)");
                else
                {
                    cat = el.Category?.Name; type = doc.GetElement(el.GetTypeId())?.Name;
                    try
                    {
                        if (el is Wall w)
                        {
                            if (w.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH)?.AsDouble() * FtToM < 0.05) problems.Add("muro de menos de 5 cm de largo");
                            if (w.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED)?.AsDouble() <= 0) problems.Add("muro sin volumen");
                        }
                        else if (el is Floor f)
                        {
                            if (f.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() <= 0) problems.Add("piso sin area");
                        }
                        else if (el is Room r)
                        {
                            if (r.Location == null) problems.Add("habitacion sin colocar");
                            else if (r.Area <= 0) problems.Add("habitacion no cerrada (area 0)");
                        }
                        else if (el is FamilyInstance fi && fi.Location == null) problems.Add("instancia sin ubicacion");
                        var bb = el.get_BoundingBox(null);
                        if (bb == null && !(el is Room) && !(el is Level) && !(el is View) && !(el is ElementType) && !(el is Material)) problems.Add("sin geometria visible (cuadro envolvente vacio)");
                        else if (bb != null && (bb.Max - bb.Min).GetLength() < 0.001) problems.Add("geometria de tamano casi cero");
                    }
                    catch (Exception ex) { problems.Add("no se pudo comprobar: " + ex.Message); }
                    if (warn.TryGetValue(id, out var wn)) problems.Add(wn + " advertencia(s) de Revit sobre este elemento (get_warnings)");
                }
                if (problems.Count > 0) bad++;
                results.Add(new Dictionary<string, object> { ["id"] = id, ["category"] = cat, ["type"] = type, ["ok"] = problems.Count == 0, ["problems"] = problems });
            }
            return new Dictionary<string, object> { ["ok"] = bad == 0, ["checked"] = ids.Count, ["with_problems"] = bad, ["elements"] = results };
        }

        // ------------------------------------------------------------------ snapshots
        private static readonly BuiltInCategory[] SnapCats =
        {
            BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows,
            BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Levels, BuiltInCategory.OST_PipeCurves, BuiltInCategory.OST_PipeFitting, BuiltInCategory.OST_PlumbingFixtures,
            BuiltInCategory.OST_Furniture, BuiltInCategory.OST_GenericModel, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns,
            BuiltInCategory.OST_Grids, BuiltInCategory.OST_Sheets,
        };

        private static string SnapName(JsonElement p, string key)
        {
            var n = GetString(p, key).Trim();
            if (!Regex.IsMatch(n, @"^[A-Za-z0-9_\-]{1,40}$")) throw new RpcException(400, "'" + key + "': 1-40 caracteres (letras, numeros, _ y -).");
            return n;
        }

        private static string SnapPath(string name) => Path.Combine(Log.Dir, "snapshots", name + ".json");

        private static Dictionary<string, string[]> BuildSnapshot(Document doc)
        {
            var d = new Dictionary<string, string[]>();
            string Mm(double v) => Math.Round(v * 304.8).ToString(CultureInfo.InvariantCulture);
            foreach (var cat in SnapCats)
                foreach (var e in new FilteredElementCollector(doc).OfCategory(cat).WhereElementIsNotElementType())
                {
                    string loc = "";
                    try
                    {
                        if (e.Location is LocationCurve lc) { var a = lc.Curve.GetEndPoint(0); var b = lc.Curve.GetEndPoint(1); loc = Mm(a.X) + "," + Mm(a.Y) + "," + Mm(a.Z) + ">" + Mm(b.X) + "," + Mm(b.Y) + "," + Mm(b.Z); }
                        else if (e.Location is LocationPoint lp) loc = Mm(lp.Point.X) + "," + Mm(lp.Point.Y) + "," + Mm(lp.Point.Z);
                        else if (e is Level lv) loc = Mm(lv.Elevation);
                        else { var bb = e.get_BoundingBox(null); if (bb != null) loc = Mm(bb.Min.X) + "," + Mm(bb.Min.Y) + "," + Mm(bb.Min.Z) + ">" + Mm(bb.Max.X) + "," + Mm(bb.Max.Y) + "," + Mm(bb.Max.Z); }
                    }
                    catch { }
                    string area = "";
                    try { var ap = e.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED); if (ap != null && ap.HasValue) area = Math.Round(ap.AsDouble() * FtToM * FtToM * 100).ToString(CultureInfo.InvariantCulture); } catch { }
                    string type = doc.GetElement(e.GetTypeId())?.Name ?? "";
                    string nm = e is Room || e is Level || e is ViewSheet ? e.Name : "";
                    d[e.Id.Value.ToString(CultureInfo.InvariantCulture)] = new[] { e.Category?.Name ?? "", type, nm, loc + "|" + area };
                }
            return d;
        }

        private static object SnapshotModel(Document doc, JsonElement p)
        {
            string name = SnapName(p, "name");
            var snap = BuildSnapshot(doc);
            Directory.CreateDirectory(Path.Combine(Log.Dir, "snapshots"));
            File.WriteAllText(SnapPath(name), JsonSerializer.Serialize(new Dictionary<string, object> { ["document"] = doc.Title, ["created"] = DateTime.Now.ToString("s"), ["elements"] = snap }));
            var byCat = snap.GroupBy(kv => kv.Value[0]).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => (object)g.Count());
            return new Dictionary<string, object> { ["name"] = name, ["elements"] = snap.Count, ["by_category"] = byCat, ["file"] = SnapPath(name) };
        }

        private static Dictionary<string, string[]> LoadSnapshot(string name)
        {
            var path = SnapPath(name);
            if (!File.Exists(path)) throw new RpcException(400, "No existe el snapshot '" + name + "' (crealo con snapshot_model).");
            using (var jd = JsonDocument.Parse(File.ReadAllText(path)))
            {
                var d = new Dictionary<string, string[]>();
                foreach (var kv in jd.RootElement.GetProperty("elements").EnumerateObject()) d[kv.Name] = kv.Value.EnumerateArray().Select(x => x.GetString()).ToArray();
                return d;
            }
        }

        private static object CompareSnapshots(Document doc, JsonElement p)
        {
            var a = LoadSnapshot(SnapName(p, "a"));
            var b = OptStr(p, "b") != null ? LoadSnapshot(SnapName(p, "b")) : BuildSnapshot(doc);
            int lim = Limit(p);
            object Row(string id, string[] v) => new Dictionary<string, object> { ["id"] = long.Parse(id, CultureInfo.InvariantCulture), ["category"] = v[0], ["type"] = v[1], ["name"] = v[2] };
            var added = b.Where(kv => !a.ContainsKey(kv.Key)).ToList();
            var removed = a.Where(kv => !b.ContainsKey(kv.Key)).ToList();
            var changed = b.Where(kv => a.TryGetValue(kv.Key, out var o) && !o.SequenceEqual(kv.Value)).ToList();
            object Why(string id) { var o = a[id]; var n = b[id]; var w = new List<string>(); if (o[1] != n[1]) w.Add("tipo " + o[1] + " -> " + n[1]); if (o[2] != n[2]) w.Add("nombre " + o[2] + " -> " + n[2]); if (o[3] != n[3]) w.Add("posicion o area"); return string.Join("; ", w); }
            return new Dictionary<string, object>
            {
                ["summary"] = new Dictionary<string, object> { ["added"] = added.Count, ["removed"] = removed.Count, ["changed"] = changed.Count, ["compared_with"] = OptStr(p, "b") ?? "modelo actual" },
                ["added"] = added.Take(lim).Select(kv => Row(kv.Key, kv.Value)).ToList(),
                ["removed"] = removed.Take(lim).Select(kv => Row(kv.Key, kv.Value)).ToList(),
                ["changed"] = changed.Take(lim).Select(kv => { var r = (Dictionary<string, object>)Row(kv.Key, kv.Value); r["what"] = Why(kv.Key); return r; }).ToList(),
            };
        }
    }
}
