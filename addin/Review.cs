// RevitMcp: herramientas de REVISION (solo lectura): advertencias, colisiones, calidad del modelo, inspeccion
// de un elemento, comparacion contra valores esperados (de los planos) y exportar una vista como imagen.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Plumbing;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private const double FtToM3 = 0.0283168466;
        private const double OneMmFt = 0.00328084;

        // ---------------------------------------------------------------- nombres de categoria en espanol
        private static readonly Dictionary<string, string> CatAlias = new Dictionary<string, string>
        {
            ["muros"] = "Walls", ["muro"] = "Walls", ["pisos"] = "Floors", ["suelos"] = "Floors", ["losas"] = "Floors",
            ["habitaciones"] = "Rooms", ["puertas"] = "Doors", ["ventanas"] = "Windows",
            ["aparatos sanitarios"] = "PlumbingFixtures", ["tuberias"] = "PipeCurves", ["accesorios de tuberia"] = "PipeFitting",
            ["conductos"] = "DuctCurves", ["equipos mecanicos"] = "MechanicalEquipment", ["equipos de plomeria"] = "PlumbingEquipment",
            ["equipos electricos"] = "ElectricalEquipment", ["luminarias"] = "LightingFixtures", ["rociadores"] = "Sprinklers",
            ["mobiliario"] = "Furniture", ["muebles"] = "Furniture", ["niveles"] = "Levels", ["cubiertas"] = "Roofs",
            ["techos"] = "Ceilings", ["escaleras"] = "Stairs", ["pilares estructurales"] = "StructuralColumns",
            ["vigas"] = "StructuralFraming", ["cimentacion"] = "StructuralFoundation", ["modelos genericos"] = "GenericModel",
            ["laminas"] = "Sheets", ["rejillas"] = "Grids", ["barandillas"] = "StairsRailing",
        };

        private static string NormText(string s)
        {
            var d = s.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder();
            foreach (var ch in d)
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(ch));
            return sb.ToString().Trim();
        }

        private static string CategoryAlias(string name)
        {
            return CatAlias.TryGetValue(NormText(name), out var en) ? en : name;
        }

        private static Dictionary<string, object> El(Element e)
        {
            string name = null;
            try { name = e.Name; } catch { }
            return new Dictionary<string, object> { ["id"] = e.Id.Value, ["category"] = e.Category?.Name, ["name"] = name };
        }

        // ---------------------------------------------------------------- advertencias de Revit
        private static object GetWarnings(Document doc, JsonElement p)
        {
            var warns = doc.GetWarnings();
            var groups = warns.GroupBy(w => w.GetDescriptionText()).OrderByDescending(g => g.Count()).ToList();
            int limit = Limit(p);
            var list = groups.Take(limit).Select(g => new Dictionary<string, object>
            {
                ["description"] = g.Key,
                ["count"] = g.Count(),
                ["severity"] = g.First().GetSeverity().ToString(),
                ["example_element_ids"] = g.SelectMany(w => w.GetFailingElements()).Select(i => i.Value).Distinct().Take(5).ToList(),
            }).ToList();
            return new Dictionary<string, object>
            {
                ["total_warnings"] = warns.Count,
                ["distinct_types"] = groups.Count,
                ["groups"] = list,
                ["note"] = groups.Count > list.Count ? "Hay mas tipos; sube 'limit'." : null,
            };
        }

        // ---------------------------------------------------------------- colisiones
        private static List<Solid> SolidsOf(Element el)
        {
            var res = new List<Solid>();
            var opt = new Options { DetailLevel = ViewDetailLevel.Fine, ComputeReferences = false };
            var geo = el.get_Geometry(opt);
            if (geo == null) return res;
            // el haz de la luminaria ("Origen de luz") es un solido de Revit, pero no es material: no cuenta como choque
            bool Real(Solid q) => q.Volume > 1e-9 && (el.Document.GetElement(q.GraphicsStyleId) as GraphicsStyle)?.GraphicsStyleCategory?.Id.Value != (long)BuiltInCategory.OST_LightingFixtureSource;
            foreach (var g in geo)
            {
                if (g is Solid s && Real(s)) res.Add(s);
                else if (g is GeometryInstance gi)
                    foreach (var g2 in gi.GetInstanceGeometry())
                        if (g2 is Solid s2 && Real(s2)) res.Add(s2);
            }
            return res;
        }

        /// <summary>Volumen (pies cubicos) de la interseccion real de las geometrias; -1 si no se pudo calcular.</summary>
        private static double IntersectionVolume(Element a, Element b)
        {
            try
            {
                var sa = SolidsOf(a); var sb = SolidsOf(b);
                if (sa.Count == 0 || sb.Count == 0) return -1;
                double total = 0; bool any = false;
                foreach (var x in sa)
                    foreach (var y in sb)
                    {
                        try
                        {
                            var r = BooleanOperationsUtils.ExecuteBooleanOperation(x, y, BooleanOperationsType.Intersect);
                            if (r != null) { total += r.Volume; any = true; }
                        }
                        catch { }
                    }
                return any ? total : -1;
            }
            catch { return -1; }
        }

        private static object CheckClashes(Document doc, JsonElement p)
        {
            var catA = ResolveCategory(GetString(p, "category_a"));
            var catB = ResolveCategory(GetString(p, "category_b"));
            double minM3 = 0.0001;
            if (p.TryGetProperty("min_volume_m3", out var mv) && mv.ValueKind == JsonValueKind.Number) minM3 = mv.GetDouble();
            int cap = 50;
            if (p.TryGetProperty("limit", out var lv) && lv.ValueKind == JsonValueKind.Number && lv.TryGetInt32(out var ln))
                cap = Math.Max(1, Math.Min(ln, 100));
            ElementLevelFilter lvl = null;
            if (p.TryGetProperty("level_id", out var li) && li.ValueKind == JsonValueKind.Number && li.TryGetInt64(out var lid))
            {
                if (!(GetElement(doc, lid) is Level)) throw new RpcException(400, "level_id no es un nivel.");
                lvl = new ElementLevelFilter(new ElementId(lid));
            }

            FilteredElementCollector Col(BuiltInCategory c)
            {
                var col = new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType();
                return lvl != null ? col.WherePasses(lvl) : col;
            }
            var listA = Col(catA).ToList();
            if (listA.Count > 400)
                throw new RpcException(400, "Hay " + listA.Count + " elementos en category_a; filtra con level_id o una categoria mas especifica (max. 400).");

            var pairs = new List<Dictionary<string, object>>();
            int found = 0, unknown = 0;
            bool partial = false;
            var sw = Stopwatch.StartNew();
            foreach (var a in listA)
            {
                if (sw.Elapsed.TotalSeconds > 20) { partial = true; break; }
                FilteredElementCollector hits;
                try { hits = Col(catB).WherePasses(new ElementIntersectsElementFilter(a)); }
                catch { continue; }                                   // elemento sin geometria
                foreach (var b in hits)
                {
                    if (b.Id == a.Id) continue;
                    if (catA == catB && b.Id.Value < a.Id.Value) continue;   // misma pareja en el otro sentido
                    double vol = IntersectionVolume(a, b);
                    if (vol >= 0 && vol * FtToM3 < minM3) continue;          // se tocan, no se cruzan
                    found++;
                    if (vol < 0) unknown++;
                    if (pairs.Count < cap)
                        pairs.Add(new Dictionary<string, object>
                        {
                            ["a"] = El(a), ["b"] = El(b),
                            ["volume_m3"] = vol < 0 ? (object)null : Math.Round(vol * FtToM3, 5),
                        });
                }
            }
            return new Dictionary<string, object>
            {
                ["checked_elements_a"] = listA.Count,
                ["clashes_found"] = found,
                ["returned"] = pairs.Count,
                ["volume_unknown"] = unknown,
                ["partial"] = partial,
                ["pairs"] = pairs,
                ["note"] = partial ? "Se corto a los 20 s; acota con level_id." :
                           unknown > 0 ? "En " + unknown + " pares no se pudo calcular el volumen (aparecen por cercania de geometria)." : null,
            };
        }

        // ---------------------------------------------------------------- inspeccion de un elemento
        private static double[] Pt(XYZ x) => new[] { Math.Round(x.X * FtToM, 3), Math.Round(x.Y * FtToM, 3), Math.Round(x.Z * FtToM, 3) };

        private static ConnectorManager ConnectorsOf(Element el)
        {
            if (el is MEPCurve mc) return mc.ConnectorManager;
            if (el is FamilyInstance fi) return fi.MEPModel?.ConnectorManager;
            return null;
        }

        private static object InspectElement(Document doc, JsonElement p)
        {
            var el = GetElement(doc, GetLong(p, "element_id"));
            var res = El(el);
            var issues = new List<string>();
            res["type"] = (doc.GetElement(el.GetTypeId()) as ElementType)?.Name;
            var lvl = doc.GetElement(el.LevelId) as Level;
            res["level"] = lvl?.Name;
            if (el.Location is LocationPoint lp) res["location_m"] = Pt(lp.Point);
            else if (el.Location is LocationCurve lc)
            {
                res["start_m"] = Pt(lc.Curve.GetEndPoint(0)); res["end_m"] = Pt(lc.Curve.GetEndPoint(1));
                res["length_m"] = Math.Round(lc.Curve.Length * FtToM, 3);
            }
            else if (!(el is ElementType)) res["location_m"] = null;
            var bb = el.get_BoundingBox(null);
            if (bb != null)
            {
                var size = new[] { (bb.Max.X - bb.Min.X) * FtToM, (bb.Max.Y - bb.Min.Y) * FtToM, (bb.Max.Z - bb.Min.Z) * FtToM };
                res["size_m"] = size.Select(v => Math.Round(v, 3)).ToArray();
                if (size.Max() > 100) issues.Add("Dimension mayor a 100 m: probablemente escala o unidades mal (familia importada?).");
                if (size.Max() < 0.001) issues.Add("Tamano casi cero: elemento degenerado.");
            }
            if (el is FamilyInstance fam)
            {
                res["family"] = fam.Symbol?.Family?.Name;
                res["host"] = fam.Host == null ? null : El(fam.Host);
                if (fam.Symbol?.Family?.IsInPlace == true) issues.Add("Familia in situ: dificil de reutilizar y pesada; valorar convertirla a familia cargable.");
                if (fam.Host == null && fam.Symbol?.Family?.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted)
                    issues.Add("Familia que requiere anfitrion pero no tiene.");
            }
            if (el is Room room)
            {
                res["area_m2"] = Math.Round(room.Area * FtToM * FtToM, 3);
                res["number"] = room.Number;
                if (room.Location == null) issues.Add("Habitacion sin colocar.");
                else if (room.Area <= 0) issues.Add("Habitacion no cerrada (area 0): revisar muros o limites de habitacion.");
            }
            var cm = ConnectorsOf(el);
            if (cm != null)
            {
                int total = 0, conn = 0;
                var open = new List<object>();
                foreach (Connector c in cm.Connectors)
                {
                    if ((c.ConnectorType & ConnectorType.Physical) == 0) continue;   // un conector logico (p. ej. el de un tablero) no admite IsConnected
                    total++;
                    if (c.IsConnected) conn++;
                    else open.Add(new Dictionary<string, object> { ["domain"] = c.Domain.ToString(), ["origin_m"] = Pt(c.Origin) });
                }
                res["connectors"] = new Dictionary<string, object> { ["total"] = total, ["connected"] = conn, ["open"] = open };
                if (total > conn) issues.Add((total - conn) + " conector(es) sin conectar.");
            }
            var empty = new List<string>();
            foreach (Parameter prm in el.Parameters)
            {
                try
                {
                    if (!prm.IsReadOnly && prm.StorageType == StorageType.String && string.IsNullOrWhiteSpace(prm.AsString()))
                        empty.Add(prm.Definition.Name);
                }
                catch { }
            }
            res["empty_text_parameters"] = empty.Take(25).ToList();
            res["issues"] = issues;
            return res;
        }

        // ---------------------------------------------------------------- revision de calidad con sugerencias
        private static Dictionary<string, object> Finding(string check, string severity, int count, string message, string suggestion, IEnumerable<long> ids)
        {
            return new Dictionary<string, object>
            {
                ["check"] = check, ["severity"] = severity, ["count"] = count,
                ["message"] = message, ["suggestion"] = suggestion, ["example_ids"] = ids.Take(10).ToList(),
            };
        }

        private static object ReviewModel(Document doc)
        {
            var findings = new List<Dictionary<string, object>>();
            var errors = new List<string>();
            var ran = new List<string>();

            void Run(string name, Action act)
            {
                ran.Add(name);
                try { act(); } catch (Exception ex) { errors.Add(name + ": " + ex.GetType().Name + ": " + ex.Message); }
            }

            Run("warnings", () =>
            {
                var w = doc.GetWarnings();
                if (w.Count == 0) return;
                var top = w.GroupBy(x => x.GetDescriptionText()).OrderByDescending(g => g.Count()).Take(3).Select(g => g.Count() + " x " + g.Key);
                findings.Add(Finding("warnings", w.Count > 50 ? "warning" : "info", w.Count,
                    w.Count + " advertencias de Revit. Mas frecuentes: " + string.Join(" | ", top),
                    "Usa get_warnings para el detalle y corrige primero los tipos mas repetidos.",
                    w.SelectMany(x => x.GetFailingElements()).Select(i => i.Value)));
            });

            var rooms = new List<Room>();
            Run("rooms", () =>
            {
                rooms = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList();
                var unplaced = rooms.Where(r => r.Location == null).ToList();
                if (unplaced.Count > 0)
                    findings.Add(Finding("rooms_unplaced", "warning", unplaced.Count, unplaced.Count + " habitacion(es) sin colocar.",
                        "Colocalas en un recinto o eliminalas.", unplaced.Select(r => r.Id.Value)));
                var open = rooms.Where(r => r.Location != null && r.Area <= 0).ToList();
                if (open.Count > 0)
                    findings.Add(Finding("rooms_not_enclosed", "error", open.Count, open.Count + " habitacion(es) no cerradas (area 0).",
                        "Cierra los muros o agrega separadores de habitacion.", open.Select(r => r.Id.Value)));
                var dup = rooms.Where(r => r.Location != null && !string.IsNullOrWhiteSpace(r.Number)).GroupBy(r => r.Number.Trim().ToLowerInvariant()).Where(g => g.Count() > 1).ToList();
                if (dup.Count > 0)
                    findings.Add(Finding("rooms_duplicate_numbers", "warning", dup.Sum(g => g.Count()), "Numeros de habitacion repetidos: " + string.Join(", ", dup.Select(g => g.First().Number)),
                        "Cada habitacion deberia tener un numero unico.", dup.SelectMany(g => g).Select(r => r.Id.Value)));
                var tiny = rooms.Where(r => r.Area > 0 && r.Area * FtToM * FtToM < 1.0).ToList();
                if (tiny.Count > 0)
                    findings.Add(Finding("rooms_tiny", "info", tiny.Count, tiny.Count + " habitacion(es) de menos de 1 m2.",
                        "Revisa si son huecos, ductos o recintos mal cerrados.", tiny.Select(r => r.Id.Value)));
            });

            Run("duplicates", () =>
            {
                var cats = new[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows,
                    BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Furniture, BuiltInCategory.OST_GenericModel };
                var dups = new List<List<Element>>();
                string Mm(double v) => Math.Round(v / OneMmFt).ToString(CultureInfo.InvariantCulture);
                string Key(Element e)
                {
                    // La ubicacion es estable; el cuadro envolvente no (las uniones de muros lo recortan).
                    if (e.Location is LocationCurve lc)
                    {
                        var a = lc.Curve.GetEndPoint(0); var b = lc.Curve.GetEndPoint(1);
                        string sa = Mm(a.X) + "," + Mm(a.Y) + "," + Mm(a.Z), sb = Mm(b.X) + "," + Mm(b.Y) + "," + Mm(b.Z);
                        return "c|" + (string.CompareOrdinal(sa, sb) <= 0 ? sa + ">" + sb : sb + ">" + sa);
                    }
                    if (e.Location is LocationPoint lp)
                        return "p|" + Mm(lp.Point.X) + "," + Mm(lp.Point.Y) + "," + Mm(lp.Point.Z) + "|" + Math.Round(lp.Rotation, 3).ToString(CultureInfo.InvariantCulture);
                    var bb = e.get_BoundingBox(null);
                    return bb == null ? null : "b|" + Mm(bb.Min.X) + "," + Mm(bb.Min.Y) + "," + Mm(bb.Min.Z) + "," + Mm(bb.Max.X) + "," + Mm(bb.Max.Y) + "," + Mm(bb.Max.Z);
                }
                foreach (var c in cats)
                {
                    var els = new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType().ToList();
                    foreach (var g in els.Select(e => new { e, k = Key(e) }).Where(x => x.k != null)
                        .GroupBy(x => x.e.GetTypeId().Value + "|" + (x.e.LevelId?.Value ?? -1) + "|" + x.k).Where(g => g.Count() > 1))
                        dups.Add(g.Select(x => x.e).ToList());
                }
                if (dups.Count > 0)
                    findings.Add(Finding("duplicate_elements", "error", dups.Sum(g => g.Count()),
                        dups.Count + " grupo(s) de elementos duplicados (mismo tipo, nivel y posicion).",
                        "Elimina el duplicado: infla cantidades y genera advertencias de elementos superpuestos.",
                        dups.SelectMany(g => g).Select(e => e.Id.Value)));
            });

            Run("short_walls", () =>
            {
                var shortW = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>()
                    .Where(w => w.Location is LocationCurve lc && lc.Curve.Length * FtToM < 0.10).ToList();
                if (shortW.Count > 0)
                    findings.Add(Finding("short_walls", "warning", shortW.Count, shortW.Count + " muro(s) de menos de 10 cm.",
                        "Suelen ser restos de edicion; elimina o une con el muro vecino.", shortW.Select(w => w.Id.Value)));
            });

            Run("levels", () =>
            {
                var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
                var plans = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null).Select(v => v.GenLevel.Id.Value).ToHashSet();
                var noPlan = levels.Where(l => !plans.Contains(l.Id.Value)).ToList();
                if (noPlan.Count > 0)
                    findings.Add(Finding("levels_without_plan", "info", noPlan.Count, noPlan.Count + " nivel(es) sin vista de planta: " + string.Join(", ", noPlan.Select(l => l.Name)),
                        "Normal en niveles de referencia (cimentacion); si son de trabajo, crea su planta.", noPlan.Select(l => l.Id.Value)));
                var sameElev = levels.GroupBy(l => (long)Math.Round(l.Elevation / OneMmFt)).Where(g => g.Count() > 1).ToList();
                if (sameElev.Count > 0)
                    findings.Add(Finding("levels_same_elevation", "warning", sameElev.Sum(g => g.Count()), "Niveles distintos a la misma elevacion.",
                        "Une o elimina el repetido.", sameElev.SelectMany(g => g).Select(l => l.Id.Value)));
            });

            Run("sheets", () =>
            {
                var sheets = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().ToList();
                var empty = new List<ViewSheet>();
                foreach (var s in sheets)
                {
                    var vps = s.GetAllViewports();
                    bool hasSchedule = new FilteredElementCollector(doc, s.Id).OfClass(typeof(ScheduleSheetInstance)).Any();
                    if (vps.Count == 0 && !hasSchedule) empty.Add(s);
                }
                if (empty.Count > 0)
                    findings.Add(Finding("sheets_empty", "warning", empty.Count, empty.Count + " lamina(s) vacias.",
                        "Coloca vistas o elimina las laminas sobrantes.", empty.Select(s => s.Id.Value)));
            });

            Run("open_connectors", () =>
            {
                var cats = new[] { BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_MechanicalEquipment, BuiltInCategory.OST_PlumbingEquipment };
                var bad = new List<FamilyInstance>();
                foreach (var c in cats)
                    foreach (var fi in new FilteredElementCollector(doc).OfCategory(c).WhereElementIsNotElementType().OfType<FamilyInstance>())
                    {
                        var cm = fi.MEPModel?.ConnectorManager;
                        if (cm != null && cm.Connectors.Cast<Connector>().Any(x => !x.IsConnected)) bad.Add(fi);
                    }
                if (bad.Count > 0)
                    findings.Add(Finding("fixtures_unconnected", "warning", bad.Count, bad.Count + " aparato(s)/equipo(s) con conectores sin conectar.",
                        "Conecta tuberias o revisa si el aparato es solo decorativo.", bad.Select(f => f.Id.Value)));
            });

            Run("pipe_slope", () =>
            {
                var flat = new List<Pipe>();
                foreach (var pp in new FilteredElementCollector(doc).OfClass(typeof(Pipe)).Cast<Pipe>())
                {
                    var lc = pp.Location as LocationCurve; if (lc == null) continue;
                    var a = lc.Curve.GetEndPoint(0); var b = lc.Curve.GetEndPoint(1);
                    double horiz = new XYZ(b.X - a.X, b.Y - a.Y, 0).GetLength();
                    if (horiz < 0.5 * lc.Curve.Length || horiz < 1.0) continue;          // casi vertical o muy corta
                    var st = doc.GetElement(pp.get_Parameter(BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as PipingSystemType;
                    if (st == null || st.SystemClassification != MEPSystemClassification.Sanitary) continue;
                    if (Math.Abs(b.Z - a.Z) / horiz < 0.01) flat.Add(pp);
                }
                if (flat.Count > 0)
                    findings.Add(Finding("sanitary_pipes_low_slope", "warning", flat.Count, flat.Count + " tuberia(s) sanitarias horizontales con menos de 1 % de pendiente.",
                        "Los desagues necesitan caida (tipico 1-2 %). Corrigela con route_pipe (slope_percent) o baja el extremo.", flat.Select(x => x.Id.Value)));
            });

            Run("unhosted_openings", () =>
            {
                var bad = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Where(f => f.Category != null && (f.Category.Id.Value == (long)BuiltInCategory.OST_Doors || f.Category.Id.Value == (long)BuiltInCategory.OST_Windows) && f.Host == null).ToList();
                if (bad.Count > 0)
                    findings.Add(Finding("openings_without_host", "error", bad.Count, bad.Count + " puerta(s)/ventana(s) sin muro anfitrion.",
                        "Colocalas sobre un muro (place_family_instance con host) o eliminalas.", bad.Select(f => f.Id.Value)));
            });

            Run("unnamed_rooms", () =>
            {
                var bad = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                    .Where(r => r.Location != null && string.IsNullOrWhiteSpace(r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString())).ToList();
                if (bad.Count > 0)
                    findings.Add(Finding("rooms_unnamed", "info", bad.Count, bad.Count + " habitacion(es) sin nombre.", "Asignales nombre con set_parameter (Name).", bad.Select(r => r.Id.Value)));
            });

            Run("thin_walls", () =>
            {
                var bad = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().Where(w => w.Width * 304.8 < 50 && w.Width > 0).ToList();
                if (bad.Count > 0)
                    findings.Add(Finding("walls_very_thin", "info", bad.Count, bad.Count + " muro(s) de menos de 5 cm de espesor.", "Revisa el tipo de muro (create_layered_type) o si son particiones ficticias.", bad.Select(w => w.Id.Value)));
            });

            Run("views_not_on_sheets", () =>
            {
                var onSheet = new HashSet<long>(new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>().Select(v => v.ViewId.Value));
                var loose = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .Where(v => !v.IsTemplate && (v.ViewType == ViewType.Section || v.ViewType == ViewType.Elevation || v.ViewType == ViewType.Detail || v.ViewType == ViewType.FloorPlan || v.ViewType == ViewType.ThreeD)
                                && !onSheet.Contains(v.Id.Value) && !(v is View3D v3 && v3.IsPerspective && false)).ToList();
                if (loose.Count > 0)
                    findings.Add(Finding("views_not_on_sheets", "info", loose.Count, loose.Count + " vista(s) no estan en ninguna lamina.", "Colocalas con layout_sheet o place_view_on_sheet si van en planos.", loose.Select(v => v.Id.Value)));
            });

            Run("in_place_families", () =>
            {
                var inPlace = new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Where(f => f.Symbol?.Family?.IsInPlace == true).ToList();
                if (inPlace.Count > 0)
                    findings.Add(Finding("in_place_families", "info", inPlace.Count, inPlace.Count + " elemento(s) de familia in situ.",
                        "Las familias in situ pesan y no se reutilizan; considera familias cargables.", inPlace.Select(f => f.Id.Value)));
            });

            var order = new Dictionary<string, int> { ["error"] = 0, ["warning"] = 1, ["info"] = 2 };
            findings = findings.OrderBy(f => order[(string)f["severity"]]).ToList();
            int Cnt(string s) => findings.Count(f => (string)f["severity"] == s);
            return new Dictionary<string, object>
            {
                ["summary"] = new Dictionary<string, object> { ["errors"] = Cnt("error"), ["warnings"] = Cnt("warning"), ["info"] = Cnt("info") },
                ["findings"] = findings,
                ["checks_run"] = ran,
                ["check_errors"] = errors,
                ["note"] = "Revision automatica de solo lectura. Para colisiones usa check_clashes; para contrastar con planos usa compare_expected y export_view_image.",
            };
        }

        // ---------------------------------------------------------------- comparar con lo esperado (planos)
        private static double Num(JsonElement e, string key, string where)
        {
            if (!e.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number)
                throw new RpcException(400, where + ": falta o es invalido '" + key + "' (numero).");
            return v.GetDouble();
        }

        private static string Txt(JsonElement e, string key)
        {
            return e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString().Trim() : null;
        }

        private static object CompareExpected(Document doc, JsonElement p)
        {
            bool hasRooms = p.TryGetProperty("rooms", out var rooms) && rooms.ValueKind == JsonValueKind.Array;
            bool hasCounts = p.TryGetProperty("counts", out var counts) && counts.ValueKind == JsonValueKind.Array;
            if (!hasRooms && !hasCounts) throw new RpcException(400, "Indica 'rooms' y/o 'counts'.");
            var result = new Dictionary<string, object>();
            int ok = 0, diff = 0, missing = 0;

            if (hasRooms)
            {
                if (rooms.GetArrayLength() > 200) throw new RpcException(400, "'rooms' admite hasta 200.");
                var model = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType()
                    .OfType<Room>().Where(r => r.Location != null).ToList();
                var used = new HashSet<long>();
                var rows = new List<object>();
                int i = 0;
                foreach (var er in rooms.EnumerateArray())
                {
                    string where = "rooms[" + i++ + "]";
                    double want = Num(er, "area_m2", where);
                    double tol = er.TryGetProperty("tolerance_pct", out var tv) && tv.ValueKind == JsonValueKind.Number ? tv.GetDouble() : 3;
                    string num = Txt(er, "number"), nm = Txt(er, "name");
                    if (num == null && nm == null) throw new RpcException(400, where + ": indica 'number' o 'name'.");
                    var cand = model.Where(r => !used.Contains(r.Id.Value) &&
                        (num != null ? string.Equals(r.Number, num, StringComparison.OrdinalIgnoreCase)
                                     : string.Equals(r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), nm, StringComparison.OrdinalIgnoreCase))).FirstOrDefault();
                    if (cand == null)
                    {
                        missing++;
                        rows.Add(new Dictionary<string, object> { ["expected"] = er.GetRawText(), ["status"] = "missing", ["message"] = "No hay una habitacion colocada con ese numero/nombre." });
                        continue;
                    }
                    used.Add(cand.Id.Value);
                    double got = cand.Area * FtToM * FtToM;
                    double dpct = want > 0 ? (got - want) / want * 100 : 0;
                    bool good = Math.Abs(dpct) <= tol;
                    if (good) ok++; else diff++;
                    rows.Add(new Dictionary<string, object>
                    {
                        ["id"] = cand.Id.Value, ["number"] = cand.Number, ["name"] = cand.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                        ["expected_m2"] = want, ["model_m2"] = Math.Round(got, 3), ["diff_pct"] = Math.Round(dpct, 1), ["status"] = good ? "ok" : "diff",
                    });
                }
                result["rooms"] = rows;
                result["rooms_not_in_expected"] = model.Where(r => !used.Contains(r.Id.Value))
                    .Select(r => new Dictionary<string, object> { ["id"] = r.Id.Value, ["number"] = r.Number, ["name"] = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(), ["model_m2"] = Math.Round(r.Area * FtToM * FtToM, 3) }).ToList();
            }

            if (hasCounts)
            {
                if (counts.GetArrayLength() > 50) throw new RpcException(400, "'counts' admite hasta 50.");
                var rows = new List<object>();
                int i = 0;
                foreach (var ec in counts.EnumerateArray())
                {
                    string where = "counts[" + i++ + "]";
                    string cat = Txt(ec, "category");
                    if (cat == null) throw new RpcException(400, where + ": falta 'category'.");
                    double want = Num(ec, "count", where);
                    string typeName = Txt(ec, "type_name");
                    var bic = ResolveCategory(cat);
                    int got = 0;
                    foreach (var e in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
                    {
                        if (typeName != null)
                        {
                            var tn = (doc.GetElement(e.GetTypeId()) as ElementType)?.Name ?? "";
                            var fn = (e as FamilyInstance)?.Symbol?.Family?.Name ?? "";
                            if (tn.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) < 0 && fn.IndexOf(typeName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        }
                        got++;
                    }
                    bool good = Math.Abs(got - want) < 0.5;
                    if (good) ok++; else diff++;
                    rows.Add(new Dictionary<string, object> { ["category"] = cat, ["type_name"] = typeName, ["expected"] = want, ["model"] = got, ["status"] = good ? "ok" : "diff" });
                }
                result["counts"] = rows;
            }
            result["summary"] = new Dictionary<string, object> { ["ok"] = ok, ["differences"] = diff, ["missing"] = missing };
            return result;
        }

        // ---------------------------------------------------------------- imagen de una vista
        private static object ExportViewImage(Document doc, JsonElement p)
        {
            View view;
            if (p.TryGetProperty("view_id", out var vi) && vi.ValueKind == JsonValueKind.Number && vi.TryGetInt64(out var vid))
                view = GetElement(doc, vid) as View ?? throw new RpcException(400, "view_id no es una vista.");
            else view = doc.ActiveView ?? throw new RpcException(409, "No hay vista activa; indica view_id (list_views).");
            if (view.IsTemplate || view.ViewType == ViewType.Schedule || view.ViewType == ViewType.ProjectBrowser ||
                view.ViewType == ViewType.SystemBrowser || view.ViewType == ViewType.Internal || view.ViewType == ViewType.Legend)
                throw new RpcException(400, "La vista '" + view.Name + "' (" + view.ViewType + ") no se puede exportar como imagen; usa una planta, seccion, alzado, 3D o lamina.");
            int px = 1600;
            if (p.TryGetProperty("pixel_size", out var pv) && pv.ValueKind == JsonValueKind.Number && pv.TryGetInt32(out var pn))
                px = Math.Max(400, Math.Min(pn, 3000));

            // El destino se valida ANTES de exportar: si no sirve, no se genera una imagen que quedaria suelta.
            string dest = null;
            if (OptStr(p, "save_to") != null)
            {
                dest = RequirePath(p, "save_to", ".png");
                if (File.Exists(dest)) throw new RpcException(400, "Ya existe " + dest + "; no se sobrescribe (usa otro nombre).");
                try { Directory.CreateDirectory(Path.GetDirectoryName(dest)); }
                catch (Exception ex) { throw new RpcException(400, "save_to: no se pudo crear la carpeta de destino: " + ex.Message); }
            }

            string dir = Path.Combine(Log.Dir, "exports");   // ~/.revit-mcp/exports (Revit usa un TEMP propio por sesion)
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "revit_mcp_view_*.png"))
                try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-24)) File.Delete(old); } catch { }
            string baseName = "revit_mcp_view_" + view.Id.Value + "_" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
            var opts = new ImageExportOptions
            {
                ExportRange = ExportRange.SetOfViews,
                FilePath = Path.Combine(dir, baseName),
                FitDirection = FitDirectionType.Horizontal,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150,
                PixelSize = px,
                ZoomType = ZoomFitType.FitToPage,
            };
            opts.SetViewsAndSheets(new List<ElementId> { view.Id });

            // Encuadre: sin esto la imagen abarca toda la extension de la vista (niveles, rejillas, marcas de corte
            // lejanas) y el modelo sale diminuto. Se recorta al modelo dentro de un grupo de transacciones que se
            // revierte despues de exportar: la vista y el modelo quedan como estaban.
            string fit = (OptStr(p, "fit") ?? "model").ToLowerInvariant();
            if (fit != "model" && fit != "view") throw new RpcException(400, "fit: 'model' (def.) o 'view'.");
            var focus = new List<ElementId>();
            if (p.TryGetProperty("focus_ids", out var fi) && fi.ValueKind == JsonValueKind.Array)
                foreach (var x in fi.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.Number && x.TryGetInt64(out var fid))
                        focus.Add((GetElement(doc, fid) ?? throw new RpcException(400, "focus_ids: no existe el elemento " + fid)).Id);
            double margin = OptNum(p, "margin_m", 0.4);
            if (margin < 0 || margin > 50) throw new RpcException(400, "margin_m: 0 a 50.");
            bool framed = false;
            var mark = ChangeMark.Take();
            using (var tg = new TransactionGroup(doc, "Claude MCP: encuadre temporal de imagen"))
            {
                tg.Start();
                try
                {
                    if (fit == "model" || focus.Count > 0)
                        framed = FrameViewToModel(doc, view, focus, margin / FtToM);
                    doc.ExportImage(opts);
                }
                finally { if (tg.GetStatus() == TransactionStatus.Started) tg.RollBack(); mark.Restore(); }
            }
            var file = Directory.GetFiles(dir, baseName + "*.png").FirstOrDefault();
            if (file == null) throw new RpcException(500, "Revit no genero la imagen de '" + view.Name + "'.");
            var res = new Dictionary<string, object>
            {
                ["view"] = new Dictionary<string, object> { ["id"] = view.Id.Value, ["name"] = view.Name, ["type"] = view.ViewType.ToString() },
                ["image_path"] = file,
                ["size_kb"] = (int)(new FileInfo(file).Length / 1024),
                ["framed_to"] = framed ? (focus.Count > 0 ? "focus_ids" : "model") : "view",
            };
            if (dest != null)
            {
                File.Copy(file, dest);
                res["saved_to"] = dest;
            }
            return res;
        }

        private static readonly BuiltInCategory[] FrameSkip =
        {
            BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids, BuiltInCategory.OST_CLines, BuiltInCategory.OST_Cameras,
            BuiltInCategory.OST_Viewers, BuiltInCategory.OST_SectionBox, BuiltInCategory.OST_VolumeOfInterest,
            // puntos base/topografico/origen: categoria de modelo pero suelen estar lejos del edificio (en 0,0)
            BuiltInCategory.OST_ProjectBasePoint, BuiltInCategory.OST_SharedBasePoint, BuiltInCategory.OST_IOS_GeoSite,
        };

        /// <summary>Recorta la vista (caja de seccion en 3D, region de recorte en plantas/cortes) a los elementos de
        /// modelo visibles o a 'focus'. Debe llamarse dentro de un TransactionGroup que luego se revierte.</summary>
        private static bool FrameViewToModel(Document doc, View view, List<ElementId> focus, double marginFt)
        {
            IEnumerable<Element> els = focus.Count > 0
                ? focus.Select(doc.GetElement)
                : new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType().ToElements();
            XYZ mn = null, mx = null;
            foreach (var e in els)
            {
                var cat = e?.Category;
                if (cat == null || (focus.Count == 0 && cat.CategoryType != CategoryType.Model)) continue;
                if (FrameSkip.Contains((BuiltInCategory)cat.Id.Value)) continue;
                var bb = e.get_BoundingBox(null);
                if (bb == null || !bb.Enabled) continue;
                var size = bb.Max - bb.Min;
                if (size.X > 3000 || size.Y > 3000 || size.Z > 3000) continue;   // topografias o basura enormes
                mn = mn == null ? bb.Min : new XYZ(Math.Min(mn.X, bb.Min.X), Math.Min(mn.Y, bb.Min.Y), Math.Min(mn.Z, bb.Min.Z));
                mx = mx == null ? bb.Max : new XYZ(Math.Max(mx.X, bb.Max.X), Math.Max(mx.Y, bb.Max.Y), Math.Max(mx.Z, bb.Max.Z));
            }
            if (mn == null) return false;
            var m = new XYZ(marginFt, marginFt, marginFt);
            mn -= m; mx += m;
            using (var t = new Transaction(doc, "encuadre"))
            {
                t.Start();
                // Una caja de referencia o una plantilla de vista mandan sobre el recorte: Revit ignora el nuevo sin avisar
                // y el modelo sale diminuto. Se sueltan aqui; el grupo de transacciones se revierte al terminar.
                if (view.ViewTemplateId != ElementId.InvalidElementId) view.ViewTemplateId = ElementId.InvalidElementId;
                var sb = view.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
                if (sb != null && !sb.IsReadOnly && sb.AsElementId() != ElementId.InvalidElementId) { sb.Set(ElementId.InvalidElementId); doc.Regenerate(); }
                if (view is View3D v3)
                {
                    if (v3.IsPerspective) { t.RollBack(); return false; }
                    v3.SetSectionBox(new BoundingBoxXYZ { Min = mn, Max = mx });
                    v3.IsSectionBoxActive = true;
                    foreach (var bic in new[] { BuiltInCategory.OST_Levels, BuiltInCategory.OST_Grids, BuiltInCategory.OST_SectionBox })
                    {
                        var c = Category.GetCategory(doc, bic);
                        if (c != null && view.CanCategoryBeHidden(c.Id)) view.SetCategoryHidden(c.Id, true);
                    }
                    // La exportacion de una 3D isometrica abarca la region de recorte, no el modelo: recortarla
                    // tambien a la proyeccion de la caja (si no, la imagen sigue enorme con el modelo diminuto).
                    CropToBox(view, mn, mx);
                }
                else if (view.ViewType == ViewType.FloorPlan || view.ViewType == ViewType.CeilingPlan || view.ViewType == ViewType.EngineeringPlan ||
                         view.ViewType == ViewType.AreaPlan || view.ViewType == ViewType.Section || view.ViewType == ViewType.Elevation)
                    CropToBox(view, mn, mx);
                else { t.RollBack(); return false; }
                t.Commit();
            }
            return true;
        }

        /// <summary>Ajusta la region de recorte de la vista a la proyeccion en pantalla de la caja [mn, mx].
        /// Conserva la profundidad (Z local) del recorte actual.</summary>
        private static void CropToBox(View view, XYZ mn, XYZ mx)
        {
            var cb = view.CropBox;
            var inv = cb.Transform.Inverse;
            double lx = double.MaxValue, ly = double.MaxValue, hx = double.MinValue, hy = double.MinValue;
            foreach (var x in new[] { mn.X, mx.X }) foreach (var y in new[] { mn.Y, mx.Y }) foreach (var z in new[] { mn.Z, mx.Z })
            {
                var q = inv.OfPoint(new XYZ(x, y, z));
                lx = Math.Min(lx, q.X); ly = Math.Min(ly, q.Y); hx = Math.Max(hx, q.X); hy = Math.Max(hy, q.Y);
            }
            view.CropBox = new BoundingBoxXYZ { Transform = cb.Transform, Min = new XYZ(lx, ly, cb.Min.Z), Max = new XYZ(hx, hy, cb.Max.Z) };
            view.CropBoxActive = true;
            view.CropBoxVisible = false;
            // Anotaciones (marcas de corte, cotas, niveles) fuera del recorte tambien agrandan la imagen.
            var ac = view.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
            if (ac != null && !ac.IsReadOnly) ac.Set(1);
        }
    }
}
