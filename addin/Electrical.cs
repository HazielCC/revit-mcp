// RevitMcp: instalaciones ELECTRICAS: familias con simbolo de planta y conector, tableros, circuitos, cuadro de tablero,
// y vistas de dibujo con lineas de detalle (diagrama unifilar, trayectorias).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.UI;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private sealed class ElecKind
        {
            public string Template; public BuiltInCategory Cat; public double W, D, H;   // caja solida en metros (ancho, fondo hacia +y, alto)
            public bool Wall, Connector; public int Volts = 127, Poles = 1; public double Va = 180;
        }

        private static ElecKind KindOf(string k)
        {
            const string lf = "Metric Lighting Fixture", ef = "Metric Electrical Fixture", ee = "Metric Electrical Equipment";
            switch (k)
            {
                case "downlight": case "pendant": case "ceiling_light": return new ElecKind { Template = lf, Cat = BuiltInCategory.OST_LightingFixtures, W = .12, D = .12, H = .05, Connector = true, Va = 9 };
                case "strip_light": return new ElecKind { Template = lf, Cat = BuiltInCategory.OST_LightingFixtures, W = 1, D = .02, H = .015, Connector = true, Va = 10 };
                case "wall_light": return new ElecKind { Template = lf, Cat = BuiltInCategory.OST_LightingFixtures, W = .1, D = .08, H = .15, Wall = true, Connector = true, Va = 9 };
                case "exhaust_fan": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_ElectricalFixtures, W = .25, D = .25, H = .05, Connector = true, Va = 25 };
                case "receptacle": case "receptacle_gfci": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_ElectricalFixtures, W = .07, D = .01, H = .115, Wall = true, Connector = true };
                case "receptacle_double": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_ElectricalFixtures, W = .115, D = .01, H = .115, Wall = true, Connector = true, Va = 360 };
                case "receptacle_220": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_ElectricalFixtures, W = .115, D = .01, H = .115, Wall = true, Connector = true, Volts = 220, Poles = 2, Va = 5000 };
                case "ac_unit": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_ElectricalFixtures, W = .85, D = .21, H = .29, Wall = true, Connector = true, Volts = 220, Poles = 2, Va = 1200 };
                case "switch": case "switch_3way": return new ElecKind { Template = ef, Cat = BuiltInCategory.OST_LightingDevices, W = .07, D = .01, H = .115, Wall = true };
                case "panel": return new ElecKind { Template = ee, Cat = BuiltInCategory.OST_ElectricalEquipment, W = .36, D = .1, H = .5, Wall = true, Connector = true, Volts = 220, Poles = 2, Va = 0 };
                default: throw new RpcException(400, "kind desconocido: " + k);
            }
        }

        /// <summary>Simbolo de planta en metros, centrado en el origen (techo) o apoyado en y=0 y hacia +y (muro).</summary>
        private static List<Curve> ElecSymbol(string k, ElecKind e, double s)
        {
            var o = new List<Curve>();
            XYZ P(double x, double y) => new XYZ(x / FtToM, y / FtToM, 0);
            void L(double x1, double y1, double x2, double y2) => o.Add(Line.CreateBound(P(x1, y1), P(x2, y2)));
            void C(double x, double y, double r)
            {   // dos medios arcos: un circulo completo no siempre se acepta como curva simbolica
                o.Add(Arc.Create(P(x, y), r / FtToM, 0, Math.PI, XYZ.BasisX, XYZ.BasisY));
                o.Add(Arc.Create(P(x, y), r / FtToM, Math.PI, 2 * Math.PI, XYZ.BasisX, XYZ.BasisY));
            }
            void Box(double x1, double y1, double x2, double y2) { L(x1, y1, x2, y1); L(x2, y1, x2, y2); L(x2, y2, x1, y2); L(x1, y2, x1, y1); }
            double r0 = s / 2, q = r0 * Math.Sqrt(.5);
            switch (k)
            {
                case "downlight": C(0, 0, r0); L(-q, -q, q, q); L(-q, q, q, -q); break;
                case "pendant": C(0, 0, r0); C(0, 0, r0 * .5); L(-q, -q, q, q); L(-q, q, q, -q); break;
                case "ceiling_light": r0 *= 1.6; q = r0 * Math.Sqrt(.5); C(0, 0, r0); L(-q, -q, q, q); L(-q, q, q, -q); break;
                case "strip_light": Box(-e.W / 2, -s * .1, e.W / 2, s * .1); break;
                case "exhaust_fan": Box(-r0, -r0, r0, r0); L(-r0, -r0, r0, r0); L(-r0, r0, r0, -r0); break;
                case "wall_light": C(0, r0, r0); L(-r0, r0, r0, r0); L(0, 0, 0, 2 * r0); break;
                case "receptacle": case "receptacle_gfci": case "receptacle_double": case "receptacle_220":
                    C(0, r0, r0);
                    if (k == "receptacle_220") { L(0, 0, 0, s); L(-r0, r0, r0, r0); L(-q, r0 - q, q, r0 + q); }
                    else { L(-r0 * .35, -s * .05, -r0 * .35, s * 1.3); L(r0 * .35, -s * .05, r0 * .35, s * 1.3); }
                    if (k == "receptacle_double") C(0, r0, r0 * 1.4);
                    if (k == "receptacle_gfci") L(-r0, s * 1.3, r0, s * 1.3);
                    break;
                case "switch": case "switch_3way":
                    L(0, 0, 0, s * 1.4); C(0, s * .3, s * .15); L(0, s * 1.4, s * .5, s * 1.4);
                    if (k == "switch_3way") L(0, s * 1.1, s * .5, s * 1.1);
                    break;
                case "ac_unit": Box(-e.W / 2, 0, e.W / 2, e.D); L(-e.W / 2, 0, e.W / 2, e.D); break;
                case "panel": Box(-e.W / 2, 0, e.W / 2, e.D); L(-e.W / 2, 0, e.W / 2, e.D); L(-e.W / 2, e.D, e.W / 2, 0); break;
            }
            return o;
        }

        private static bool SetIfWritable(Element e, BuiltInParameter b, double v)
        {
            var q = e.get_Parameter(b);
            if (q == null || q.IsReadOnly || q.StorageType != StorageType.Double) return false;
            return q.Set(v);
        }

        /// <summary>Busca una plantilla por nombre en la carpeta configurada y, si no esta, en las de los demas idiomas (Revit en espanol trae las suyas con otros nombres).</summary>
        private static string FindFamilyTemplate(UIApplication app, string name) => FindFamilyTemplate(app.Application.FamilyTemplatePath, name);

        private static string FindFamilyTemplate(string root, string name)
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
            foreach (var dir in new[] { root, Path.GetDirectoryName(root.TrimEnd('\\')) })
            {
                if (dir == null || !Directory.Exists(dir) || dir.IndexOf("Family Templates", StringComparison.OrdinalIgnoreCase) < 0) continue;
                var hit = Directory.EnumerateFiles(dir, name + ".rft", SearchOption.AllDirectories).OrderBy(f => f.Length).FirstOrDefault();
                if (hit != null) return hit;
            }
            return null;
        }

        private static object CreateElectricalFamily(UIApplication app, JsonElement p)
        {
            var path = RequirePath(p, "path", ".rfa");
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + path);
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new RpcException(400, "No existe la carpeta: " + Path.GetDirectoryName(path));
            string kind = GetString(p, "kind").Trim().ToLowerInvariant();
            var e = KindOf(kind);
            double volts = OptNum(p, "voltage", e.Volts), va = OptNum(p, "load_va", e.Va), size = OptNum(p, "symbol_m", .12);
            int poles = (int)OptNum(p, "poles", e.Poles);
            if (volts < 12 || volts > 1000) throw new RpcException(400, "voltage: 12 a 1000.");
            if (va < 0 || va > 1000000) throw new RpcException(400, "load_va: 0 a 1000000.");
            if (poles < 1 || poles > 3) throw new RpcException(400, "poles: 1 a 3.");
            if (size < .03 || size > 1) throw new RpcException(400, "symbol_m: 0.03 a 1.");
            if (kind == "strip_light" || kind == "ac_unit") e.W = OptNum(p, "length_m", e.W);
            if (e.W < .05 || e.W > 20) throw new RpcException(400, "length_m: 0.05 a 20.");
            double drop = OptNum(p, "drop_m", 0);
            if (drop < 0 || drop > 20) throw new RpcException(400, "drop_m: 0 a 20.");

            string tpl = p.TryGetProperty("template", out var tv) && tv.ValueKind == JsonValueKind.String ? RequirePath(p, "template", ".rft")
                : FindFamilyTemplate(app, e.Template) ?? throw new RpcException(400, "No se encontro la plantilla '" + e.Template + "'; pasa 'template' con la ruta de una plantilla electrica basada en nivel (list_family_templates).");
            if (!File.Exists(tpl)) throw new RpcException(400, "No existe la plantilla: " + tpl);

            var fam = app.Application.NewFamilyDocument(tpl);
            var notes = new List<string>();
            bool hasConn = false;
            try
            {
                using (var t = new Transaction(fam, "familia electrica"))
                {
                    t.Start();
                    if (fam.OwnerFamily.FamilyCategory?.BuiltInCategory != e.Cat) fam.OwnerFamily.FamilyCategory = Category.GetCategory(fam, e.Cat);
                    if (kind == "panel")
                    {   // sin tipo de pieza "tablero" Revit rechaza cualquier sistema de distribucion
                        var pt = fam.OwnerFamily.get_Parameter(BuiltInParameter.FAMILY_CONTENT_PART_TYPE);
                        if (pt == null || pt.IsReadOnly || !pt.Set((int)PartType.PanelBoard)) notes.Add("No se pudo marcar la familia como tablero (tipo de pieza).");
                    }
                    var sp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, XYZ.Zero));
                    double x = e.W / 2 / FtToM, y0 = e.Wall ? 0 : -e.D / 2 / FtToM, y1 = e.Wall ? e.D / FtToM : e.D / 2 / FtToM;
                    var loop = new CurveArray();
                    var v = new[] { new XYZ(-x, y0, 0), new XYZ(x, y0, 0), new XYZ(x, y1, 0), new XYZ(-x, y1, 0) };
                    for (int i = 0; i < 4; i++) loop.Append(Line.CreateBound(v[i], v[(i + 1) % 4]));
                    var arr = new CurveArrArray(); arr.Append(loop);
                    var ext = fam.FamilyCreate.NewExtrusion(true, arr, sp, e.H / FtToM);
                    fam.Regenerate();
                    // el origen queda al centro de la caja en muro y en la cara inferior en techo
                    if (e.Wall) { ext.StartOffset = -e.H / 2 / FtToM; ext.EndOffset = e.H / 2 / FtToM; fam.Regenerate(); }
                    // en planta solo se ve el simbolo; la caja queda para 3D, cortes y alzados
                    ext.SetVisibility(new FamilyElementVisibility(FamilyElementVisibilityType.Model) { IsShownInTopBottom = false, IsShownInPlanRCPCut = false });
                    foreach (var c in ElecSymbol(kind, e, size)) fam.FamilyCreate.NewSymbolicCurve(c, sp);
                    if (drop > 0)
                    {
                        // Linea invisible hacia el piso: sin ella Revit no muestra en planta lo que esta por encima del plano de corte.
                        var vp = SketchPlane.Create(fam, Plane.CreateByNormalAndOrigin(XYZ.BasisY, XYZ.Zero));
                        var mc = fam.FamilyCreate.NewModelCurve(Line.CreateBound(new XYZ(0, 0, -drop / FtToM), XYZ.Zero), vp);
                        var inv = Category.GetCategory(fam, BuiltInCategory.OST_InvisibleLines)?.GetGraphicsStyle(GraphicsStyleType.Projection)
                                  ?? new FilteredElementCollector(fam).OfClass(typeof(GraphicsStyle)).Cast<GraphicsStyle>().FirstOrDefault(g => g.GraphicsStyleCategory?.BuiltInCategory == BuiltInCategory.OST_InvisibleLines);
                        if (inv != null) mc.LineStyle = inv; else notes.Add("No se encontro el estilo de linea invisible; la linea auxiliar de " + drop + " m se vera en 3D.");
                    }
                    if (e.Connector)
                    {
                        var face = Faces(ext).OfType<PlanarFace>().OrderByDescending(f => e.Wall ? -f.FaceNormal.Y : f.FaceNormal.Z).First();
                        var conn = ConnectorElement.CreateElectricalConnector(fam, ElectricalSystemType.PowerBalanced, face.Reference);
                        fam.Regenerate();
                        var np = conn.get_Parameter(BuiltInParameter.RBS_ELEC_NUMBER_OF_POLES);
                        if (np != null && !np.IsReadOnly) np.Set(poles); else notes.Add("No se pudo fijar el numero de polos.");
                        if (!SetIfWritable(conn, BuiltInParameter.RBS_ELEC_VOLTAGE, UnitUtils.ConvertToInternalUnits(volts, UnitTypeId.Volts))) notes.Add("No se pudo fijar la tension.");
                        if (kind != "panel" && !SetIfWritable(conn, BuiltInParameter.RBS_ELEC_APPARENT_LOAD, UnitUtils.ConvertToInternalUnits(va, UnitTypeId.VoltAmperes))) notes.Add("No se pudo fijar la carga.");
                        hasConn = true;
                    }
                    if (t.Commit() != TransactionStatus.Committed) throw new RpcException(500, "Revit no acepto la geometria de la familia.");
                }
                fam.SaveAs(path);
            }
            finally { try { fam.Close(false); } catch { } }
            var res = new Dictionary<string, object>
            {
                ["path"] = path, ["kind"] = kind, ["category"] = e.Cat.ToString().Substring(4), ["connector"] = hasConn,
                ["note"] = "Cargala con load_family y colocala con place_family_instance (elevation_m = altura; las de muro apuntan a +y: usa rotation_deg).",
            };
            if (hasConn) { res["voltage"] = volts; res["poles"] = poles; if (kind != "panel") res["load_va"] = va; }
            if (notes.Count > 0) res["warnings"] = notes;
            return res;
        }

        private static IEnumerable<Face> Faces(Element el)
        {
            foreach (var g in el.get_Geometry(new Options { ComputeReferences = true }))
                if (g is Solid s) foreach (Face f in s.Faces) yield return f;
        }

        // ------------------------------------------------------------------ tablero y circuitos
        private static VoltageType VoltageFor(Document doc, ElectricalSetting es, double volts)
        {
            // OJO: VoltageType trabaja en volts, no en unidades internas (con unidades internas ningun tablero admitia el sistema)
            var have = new FilteredElementCollector(doc).OfClass(typeof(VoltageType)).Cast<VoltageType>().FirstOrDefault(v => Math.Abs(v.ActualValue - volts) < volts * .001);
            if (have != null) return have;
            string name = volts.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " V";
            return es.AddVoltageType(name, volts, volts * .9, volts * 1.1);
        }

        private static FamilyInstance PanelOf(Document doc, JsonElement p)
        {
            var fi = GetElement(doc, GetLong(p, "panel_id")) as FamilyInstance;
            if (fi == null || !(fi.MEPModel is ElectricalEquipment)) throw new RpcException(400, "panel_id no es un tablero (equipo electrico).");
            return fi;
        }

        private static object SetupPanel(Document doc, JsonElement p)
        {
            var panel = PanelOf(doc, p);
            string name = OptStr(p, "name");
            double ll = OptNum(p, "voltage_ll", 220), lg = OptNum(p, "voltage_lg", 127);
            int phases = (int)OptNum(p, "phases", 1), wires = (int)OptNum(p, "wires", phases == 3 ? 4 : 3), slots = (int)OptNum(p, "slots", 0);
            double main = OptNum(p, "main_a", 0);
            if (phases != 1 && phases != 3) throw new RpcException(400, "phases: 1 (tambien 2 fases + neutro, 220/127) o 3.");
            if (phases == 1 ? wires < 2 || wires > 3 : wires < 3 || wires > 4) throw new RpcException(400, "wires: 2 o 3 con phases=1; 3 o 4 con phases=3.");
            if (ll < 12 || ll > 1000 || lg < 12 || lg > 1000 || lg >= ll) throw new RpcException(400, "voltage_ll debe ser mayor que voltage_lg (12 a 1000 V).");
            if (slots < 0 || slots > 84 || main < 0 || main > 6000) throw new RpcException(400, "slots: 1 a 84; main_a: hasta 6000.");
            return InTransaction(doc, "Claude MCP: setup_panel", () =>
            {
                var notes = new List<string>();
                var es = ElectricalSetting.GetElectricalSettings(doc);
                var vll = VoltageFor(doc, es, ll); var vlg = VoltageFor(doc, es, lg);
                var phase = phases == 3 ? ElectricalPhase.ThreePhase : ElectricalPhase.SinglePhase;
                var ds = new FilteredElementCollector(doc).OfClass(typeof(DistributionSysType)).Cast<DistributionSysType>().FirstOrDefault(d =>
                    d.ElectricalPhase == phase && d.NumWires == wires && d.VoltageLineToLine?.Id == vll.Id && d.VoltageLineToGround?.Id == vlg.Id);
                if (ds == null)
                    ds = es.AddDistributionSysType("MCP " + ll.ToString("0.#") + "/" + lg.ToString("0.#") + " V " + phases + "F " + wires + "H", phase,
                        phases == 3 ? ElectricalPhaseConfiguration.Wye : ElectricalPhaseConfiguration.Undefined, wires, vll, vlg);
                doc.Regenerate();
                var eq = (ElectricalEquipment)panel.MEPModel;
                if (!eq.IsValidDistributionSystem(ds))
                {
                    var ok = new FilteredElementCollector(doc).OfClass(typeof(DistributionSysType)).Cast<DistributionSysType>().Select(d => d.Name + (eq.IsValidDistributionSystem(d) ? " (valido)" : " (no)"));
                    throw new RpcException(400, "Revit no admite el sistema '" + ds.Name + "' en este tablero: revisa tension y polos del conector de su familia (" + panel.get_Parameter(BuiltInParameter.RBS_ELECTRICAL_DATA)?.AsString() + "). Sistemas del proyecto: " + string.Join(", ", ok) + ".");
                }
                eq.DistributionSystem = ds;
                if (name != null) { var np = panel.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME); if (np != null && !np.IsReadOnly) np.Set(name); }
                if (slots > 0)
                {
                    var sp = panel.get_Parameter(BuiltInParameter.RBS_ELEC_MAX_POLE_BREAKERS) ?? panel.Symbol.get_Parameter(BuiltInParameter.RBS_ELEC_MAX_POLE_BREAKERS);
                    if (sp == null || sp.IsReadOnly || !sp.Set(slots)) notes.Add("No se pudo fijar el numero de espacios.");
                }
                if (main > 0 && !SetIfWritable(panel, BuiltInParameter.RBS_ELEC_PANEL_MCB_RATING_PARAM, UnitUtils.ConvertToInternalUnits(main, UnitTypeId.Amperes))) notes.Add("No se pudo fijar el interruptor principal.");
                doc.Regenerate();
                var res = new Dictionary<string, object> { ["id"] = panel.Id.Value, ["name"] = panel.get_Parameter(BuiltInParameter.RBS_ELEC_PANEL_NAME)?.AsString(), ["distribution_system"] = ds.Name };
                if (notes.Count > 0) res["warnings"] = notes;
                return res;
            });
        }

        private static Dictionary<string, object> CircuitInfo(ElectricalSystem s)
        {
            double U(double v, ForgeTypeId u) => Math.Round(UnitUtils.ConvertFromInternalUnits(v, u), 2);
            var d = new Dictionary<string, object> { ["id"] = s.Id.Value, ["panel"] = s.PanelName, ["number"] = s.CircuitNumber, ["name"] = s.LoadName };
            void Try(string k, Func<object> f) { try { d[k] = f(); } catch { d[k] = null; } }
            Try("poles", () => s.PolesNumber); Try("voltage", () => U(s.Voltage, UnitTypeId.Volts)); Try("load_va", () => U(s.ApparentLoad, UnitTypeId.VoltAmperes));
            Try("current_a", () => U(s.ApparentCurrent, UnitTypeId.Amperes)); Try("rating_a", () => U(s.Rating, UnitTypeId.Amperes));
            Try("load_a_va", () => U(s.ApparentLoadPhaseA, UnitTypeId.VoltAmperes)); Try("load_b_va", () => U(s.ApparentLoadPhaseB, UnitTypeId.VoltAmperes));
            Try("length_m", () => Math.Round(s.Length * FtToM, 2)); Try("wire", () => s.WireSizeString);
            Try("elements", () => s.Elements.Cast<Element>().Select(x => x.Id.Value).OrderBy(x => x).ToList());
            return d;
        }

        private static object CreateCircuit(Document doc, JsonElement p)
        {
            if (!p.TryGetProperty("element_ids", out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() == 0 || a.GetArrayLength() > 100)
                throw new RpcException(400, "'element_ids' debe ser una lista de 1 a 100 ids.");
            var ids = new List<ElementId>();
            foreach (var x in a.EnumerateArray())
            {
                if (x.ValueKind != JsonValueKind.Number || !x.TryGetInt64(out var id)) throw new RpcException(400, "element_ids: ids enteros.");
                var fi = GetElement(doc, id) as FamilyInstance;
                var free = fi?.MEPModel?.ConnectorManager?.Connectors.Cast<Connector>().Where(c => c.Domain == Domain.DomainElectrical).ToList();
                if (free == null || free.Count == 0) throw new RpcException(400, "El elemento " + id + " no tiene conector electrico.");
                var used = fi.MEPModel.GetElectricalSystems();
                if (used != null && used.Any(s => s.SystemType == ElectricalSystemType.PowerCircuit && s.BaseEquipment?.Id != fi.Id)) throw new RpcException(409, "El elemento " + id + " ya pertenece a un circuito.");
                if (!ids.Contains(fi.Id)) ids.Add(fi.Id);
            }
            FamilyInstance panel = p.TryGetProperty("panel_id", out var pv) && pv.ValueKind == JsonValueKind.Number ? PanelOf(doc, p) : null;
            string name = OptStr(p, "name"); double rating = OptNum(p, "rating_a", 0);
            if (rating < 0 || rating > 6000) throw new RpcException(400, "rating_a: hasta 6000.");
            return InTransaction(doc, "Claude MCP: create_circuit", () =>
            {
                ElectricalSystem sys;
                try { sys = ElectricalSystem.Create(doc, ids, ElectricalSystemType.PowerCircuit); }
                catch (Autodesk.Revit.Exceptions.ArgumentException) { throw new RpcException(400, "Revit no pudo crear el circuito: los elementos deben tener conector de fuerza con la misma tension y polos."); }
                if (sys == null) throw new RpcException(400, "Revit no pudo crear el circuito (tension o polos distintos entre los elementos).");
                doc.Regenerate();
                if (sys.Elements.Size != ids.Count) throw new RpcException(400, "Solo " + sys.Elements.Size + " de " + ids.Count + " elementos entraron al circuito: revisa que tengan la misma tension y polos.");
                if (panel != null)
                    try { sys.SelectPanel(panel); }
                    catch (Autodesk.Revit.Exceptions.InvalidOperationException) { throw new RpcException(400, "El tablero no admite el circuito: asignale sistema de distribucion con setup_panel, y revisa tension y espacios libres."); }
                if (rating > 0 && !SetIfWritable(sys, BuiltInParameter.RBS_ELEC_CIRCUIT_RATING_PARAM, UnitUtils.ConvertToInternalUnits(rating, UnitTypeId.Amperes))) throw new RpcException(400, "Revit no acepto rating_a.");
                if (name != null) sys.get_Parameter(BuiltInParameter.RBS_ELEC_CIRCUIT_NAME)?.Set(name);
                doc.Regenerate();
                return CircuitInfo(sys);
            });
        }

        private static object ListCircuits(Document doc, JsonElement p)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(ElectricalSystem)).Cast<ElectricalSystem>().Where(s => s.SystemType == ElectricalSystemType.PowerCircuit);
            if (p.TryGetProperty("panel_id", out var pv) && pv.ValueKind == JsonValueKind.Number) { var panel = PanelOf(doc, p); all = all.Where(s => s.BaseEquipment?.Id == panel.Id); }
            var list = all.Select(CircuitInfo).OrderBy(d => (string)d["panel"]).ThenBy(d => ((string)d["number"] ?? "").PadLeft(12)).ToList();
            double Sum(string k) => Math.Round(list.Sum(d => d[k] is double v ? v : 0), 1);
            return new Dictionary<string, object> { ["total"] = list.Count, ["load_va"] = Sum("load_va"), ["load_a_va"] = Sum("load_a_va"), ["load_b_va"] = Sum("load_b_va"), ["circuits"] = list.Take(Limit(p)).ToList() };
        }

        private static object CreatePanelSchedule(Document doc, JsonElement p)
        {
            var panel = PanelOf(doc, p); string name = OptStr(p, "name");
            return InTransaction(doc, "Claude MCP: create_panel_schedule", () =>
            {
                var v = PanelScheduleView.CreateInstanceView(doc, panel.Id) ?? throw new RpcException(400, "Revit no pudo crear el cuadro: asigna antes el sistema de distribucion con setup_panel.");
                if (name != null) v.Name = name;
                return new Dictionary<string, object> { ["id"] = v.Id.Value, ["name"] = v.Name };
            });
        }

        // ------------------------------------------------------------------ dibujo
        private static object CreateDraftingView(Document doc, JsonElement p)
        {
            string name = GetString(p, "name").Trim(); int scale = (int)OptNum(p, "scale", 1);
            if (scale < 1 || scale > 1000) throw new RpcException(400, "scale: 1 a 1000.");
            if (new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase) && v.ViewType == ViewType.DraftingView))
                throw new RpcException(400, "Ya existe una vista de dibujo llamada '" + name + "'.");
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(t => t.ViewFamily == ViewFamily.Drafting) ?? throw new RpcException(400, "El proyecto no tiene tipo de vista de dibujo.");
            return InTransaction(doc, "Claude MCP: create_drafting_view", () =>
            {
                var v = ViewDrafting.Create(doc, vft.Id); v.Name = name; v.Scale = scale;
                return new Dictionary<string, object> { ["id"] = v.Id.Value, ["name"] = v.Name, ["scale"] = v.Scale };
            });
        }

        /// <summary>Cajetin sencillo del tamano pedido: solo contorno (y marco interior opcional), con el origen en la esquina inferior izquierda.</summary>
        private static object CreateTitleBlockFamily(UIApplication app, JsonElement p)
        {
            var path = RequirePath(p, "path", ".rfa");
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + path);
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new RpcException(400, "No existe la carpeta: " + Path.GetDirectoryName(path));
            double w = GetDouble0(p, "width_mm"), h = GetDouble0(p, "height_mm"), b = OptNum(p, "border_mm", 0);
            if (w < 50 || w > 2000 || h < 50 || h > 2000 || b < 0 || b > Math.Min(w, h) / 3) throw new RpcException(400, "width_mm y height_mm: 50 a 2000; border_mm: hasta un tercio del lado menor.");
            string tpl = p.TryGetProperty("template", out var tv) && tv.ValueKind == JsonValueKind.String ? RequirePath(p, "template", ".rft")
                : FindFamilyTemplate(app, "New Size metric") ?? throw new RpcException(400, "No se encontro la plantilla de cajetin 'New Size metric'; pasa 'template' con su ruta.");
            if (!File.Exists(tpl)) throw new RpcException(400, "No existe la plantilla: " + tpl);
            var fam = app.Application.NewFamilyDocument(tpl);
            try
            {
                using (var t = new Transaction(fam, "cajetin"))
                {
                    t.Start();
                    if (fam.OwnerFamily.FamilyCategory?.BuiltInCategory != BuiltInCategory.OST_TitleBlocks) throw new RpcException(400, "La plantilla no es de cajetin.");
                    var view = new FilteredElementCollector(fam).OfClass(typeof(View)).Cast<View>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.DrawingSheet) ?? throw new RpcException(400, "La plantilla de cajetin no tiene vista de lamina.");
                    // El contorno de la plantilla no se puede borrar: se quitan sus cotas y se mueven sus cuatro lados.
                    foreach (var id in new FilteredElementCollector(fam).OfClass(typeof(Dimension)).ToElementIds().ToList()) if (fam.GetElement(id) != null) fam.Delete(id);
                    var side = new FilteredElementCollector(fam).OfClass(typeof(CurveElement)).Cast<CurveElement>().Where(c => c.GeometryCurve is Line).ToList();
                    if (side.Count != 4) throw new RpcException(400, "La plantilla de cajetin no trae un contorno de cuatro lineas (usa 'New Size metric').");
                    XYZ Mid(CurveElement c) => c.GeometryCurve.Evaluate(.5, true);
                    bool Vert(CurveElement c) => Math.Abs(((Line)c.GeometryCurve).Direction.X) < .5;
                    var vs = side.Where(Vert).OrderBy(c => Mid(c).X).ToList(); var hs = side.Where(c => !Vert(c)).OrderBy(c => Mid(c).Y).ToList();
                    if (vs.Count != 2 || hs.Count != 2) throw new RpcException(400, "El contorno de la plantilla no es un rectangulo.");
                    void ToX(CurveElement c, double mm) { var d = mm / 304.8 - Mid(c).X; if (Math.Abs(d) > 1e-9) { ElementTransformUtils.MoveElement(fam, c.Id, new XYZ(d, 0, 0)); fam.Regenerate(); } }
                    void ToY(CurveElement c, double mm) { var d = mm / 304.8 - Mid(c).Y; if (Math.Abs(d) > 1e-9) { ElementTransformUtils.MoveElement(fam, c.Id, new XYZ(0, d, 0)); fam.Regenerate(); } }
                    ToX(vs[0], 0); ToX(vs[1], w); ToY(hs[0], 0); ToY(hs[1], h);
                    if (hs.Any(c => Math.Abs(c.GeometryCurve.Length * 304.8 - w) > .1) || vs.Any(c => Math.Abs(c.GeometryCurve.Length * 304.8 - h) > .1)) throw new RpcException(500, "Revit no ajusto el contorno del cajetin al tamano pedido.");
                    if (b > 0)
                    {
                        var q = new[] { new XYZ(b, b, 0), new XYZ(w - b, b, 0), new XYZ(w - b, h - b, 0), new XYZ(b, h - b, 0) };
                        for (int i = 0; i < 4; i++) fam.FamilyCreate.NewDetailCurve(view, Line.CreateBound(q[i] / 304.8, q[(i + 1) % 4] / 304.8));
                    }
                    if (t.Commit() != TransactionStatus.Committed) throw new RpcException(500, "Revit no acepto el cajetin.");
                }
                fam.SaveAs(path);
            }
            finally { try { fam.Close(false); } catch { } }
            return new Dictionary<string, object> { ["path"] = path, ["width_mm"] = w, ["height_mm"] = h, ["note"] = "Cargalo con load_family y usalo en create_sheet (title_block = nombre del archivo). No lleva rotulos automaticos: la API no permite crear etiquetas; rotula la lamina con create_text_note." };
        }

        /// <summary>Prepara una vista para plano: suelta plantilla y caja de referencia, y fija escala, recorte, disciplina, nivel de detalle, corte y categorias ocultas.</summary>
        private static object ConfigureView(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.IsTemplate || view is ViewSchedule || view is ViewSheet) throw new RpcException(400, "configure_view no se aplica a plantillas, tablas ni laminas.");
            int scale = (int)OptNum(p, "scale", 0); double cut = OptNum(p, "cut_height_m", double.NaN), low = OptNum(p, "bottom_height_m", double.NaN);
            string disc = OptStr(p, "discipline"), det = OptStr(p, "detail_level"); double turn = OptNum(p, "rotate_deg", double.NaN);
            if (!double.IsNaN(turn) && !(view is ViewPlan)) throw new RpcException(400, "rotate_deg solo se admite en plantas.");
            if (scale < 0 || scale > 5000) throw new RpcException(400, "scale: 1 a 5000.");
            XYZ a = null, b = null;
            if (p.TryGetProperty("crop", out var cr))
            {
                if (cr.ValueKind != JsonValueKind.Array || cr.GetArrayLength() != 4 || cr.EnumerateArray().Any(q => q.ValueKind != JsonValueKind.Number)) throw new RpcException(400, "crop: [x_min, y_min, x_max, y_max] en metros.");
                var c = cr.EnumerateArray().Select(q => q.GetDouble() / FtToM).ToArray();
                if (c[2] - c[0] < .1 || c[3] - c[1] < .1) throw new RpcException(400, "crop: x_max y y_max deben ser mayores que x_min y y_min.");
                if (!(view is ViewPlan)) throw new RpcException(400, "crop solo se admite en plantas.");
                double z = ((ViewPlan)view).GenLevel?.Elevation ?? 0; a = new XYZ(c[0], c[1], z); b = new XYZ(c[2], c[3], z);
            }
            if (!double.IsNaN(cut) && (!(view is ViewPlan) || cut < .05 || cut > 20)) throw new RpcException(400, "cut_height_m: 0.05 a 20, solo en plantas.");
            if (!double.IsNaN(low) && (!(view is ViewPlan) || view.ViewType == ViewType.CeilingPlan || low < -20 || low > 20)) throw new RpcException(400, "bottom_height_m: -20 a 20, solo en plantas de piso (no de techo).");
            var hide = new List<BuiltInCategory>();
            if (p.TryGetProperty("hide_categories", out var hc) && hc.ValueKind == JsonValueKind.Array) foreach (var q in hc.EnumerateArray()) hide.Add(ResolveCategory(q.GetString()));
            return InTransaction(doc, "Claude MCP: configure_view", () =>
            {
                var notes = new List<string>();
                if (view.ViewTemplateId != ElementId.InvalidElementId) { notes.Add("Se solto la plantilla de vista '" + doc.GetElement(view.ViewTemplateId)?.Name + "'."); view.ViewTemplateId = ElementId.InvalidElementId; }
                if (scale > 0) view.Scale = scale;
                if (det != null) view.DetailLevel = det == "coarse" ? ViewDetailLevel.Coarse : det == "medium" ? ViewDetailLevel.Medium : ViewDetailLevel.Fine;
                if (disc != null) view.Discipline = disc == "electrical" ? ViewDiscipline.Electrical : disc == "mechanical" ? ViewDiscipline.Mechanical : disc == "plumbing" ? ViewDiscipline.Plumbing :
                    disc == "structural" ? ViewDiscipline.Structural : disc == "coordination" ? ViewDiscipline.Coordination : ViewDiscipline.Architectural;
                if (!double.IsNaN(cut))
                {
                    var vr = ((ViewPlan)view).GetViewRange(); double h = cut / FtToM;
                    if (vr.GetLevelId(PlanViewPlane.TopClipPlane) == vr.GetLevelId(PlanViewPlane.CutPlane) && vr.GetOffset(PlanViewPlane.TopClipPlane) < h) vr.SetOffset(PlanViewPlane.TopClipPlane, h);
                    vr.SetOffset(PlanViewPlane.CutPlane, h);
                    try { ((ViewPlan)view).SetViewRange(vr); } catch (Autodesk.Revit.Exceptions.ArgumentException ex) { throw new RpcException(400, "Revit no acepto cut_height_m: " + ex.Message); }
                }
                if (!double.IsNaN(low))
                {
                    var vr = ((ViewPlan)view).GetViewRange(); double h = low / FtToM; var lv = ((ViewPlan)view).GenLevel;
                    if (lv != null) { vr.SetLevelId(PlanViewPlane.BottomClipPlane, lv.Id); vr.SetLevelId(PlanViewPlane.ViewDepthPlane, lv.Id); }
                    vr.SetOffset(PlanViewPlane.BottomClipPlane, h); vr.SetOffset(PlanViewPlane.ViewDepthPlane, h);
                    try { ((ViewPlan)view).SetViewRange(vr); } catch (Autodesk.Revit.Exceptions.ArgumentException ex) { throw new RpcException(400, "Revit no acepto bottom_height_m: " + ex.Message); }
                }
                if (a != null)
                {
                    var sb = view.get_Parameter(BuiltInParameter.VIEWER_VOLUME_OF_INTEREST_CROP);
                    if (sb != null && !sb.IsReadOnly && sb.AsElementId() != ElementId.InvalidElementId) { sb.Set(ElementId.InvalidElementId); notes.Add("Se solto la caja de referencia de la vista."); doc.Regenerate(); }
                    if (!double.IsNaN(turn)) { CropToBox(view, a, b); doc.Regenerate(); RotatePlan(doc, view, turn); }   // primero centrado, luego girado y ajustado
                    CropToBox(view, a, b);
                }
                else if (!double.IsNaN(turn)) RotatePlan(doc, view, turn);
                foreach (var h in hide)
                {
                    var id = new ElementId(h);
                    if (Category.GetCategory(doc, h) != null && view.CanCategoryBeHidden(id)) view.SetCategoryHidden(id, true); else notes.Add("No se pudo ocultar " + h + ".");
                }
                doc.Regenerate();
                var res = new Dictionary<string, object> { ["id"] = view.Id.Value, ["name"] = view.Name, ["scale"] = view.Scale, ["discipline"] = view.HasViewDiscipline() ? view.Discipline.ToString() : null, ["detail_level"] = view.DetailLevel.ToString() };
                if (notes.Count > 0) res["notes"] = notes;
                return res;
            });
        }

        private static object DrawDetailLines(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view.IsTemplate || !(view is ViewPlan || view is ViewDrafting || view is ViewSection || view is ViewSheet)) throw new RpcException(400, "Las lineas de detalle van en plantas, secciones, vistas de dibujo o laminas.");
            if (!p.TryGetProperty("curves", out var cs) || cs.ValueKind != JsonValueKind.Array || cs.GetArrayLength() == 0 || cs.GetArrayLength() > 500) throw new RpcException(400, "'curves': 1 a 500.");
            string style = OptStr(p, "line_style");
            var o = view is ViewPlan ? XYZ.Zero : view.Origin; var r = view is ViewPlan ? XYZ.BasisX : view.RightDirection; var u = view is ViewPlan ? XYZ.BasisY : view.UpDirection;
            double z = view is ViewPlan vp && vp.GenLevel != null ? vp.GenLevel.Elevation : 0;
            XYZ Pt2(JsonElement q)
            {
                if (q.ValueKind != JsonValueKind.Array || q.GetArrayLength() != 2 || q[0].ValueKind != JsonValueKind.Number || q[1].ValueKind != JsonValueKind.Number) throw new RpcException(400, "Los puntos son [x, y] en metros.");
                double a = q[0].GetDouble(), b = q[1].GetDouble();
                if (!(Math.Abs(a) < 10000 && Math.Abs(b) < 10000)) throw new RpcException(400, "Punto fuera de rango.");
                return o + r * (a / FtToM) + u * (b / FtToM) + new XYZ(0, 0, z);
            }
            var curves = new List<Curve>(); int n = 0;
            foreach (var c in cs.EnumerateArray())
            {
                try
                {
                    if (c.TryGetProperty("center", out var ce))
                    {
                        var m = Pt2(ce); double rad = GetDouble0(c, "radius_m") / FtToM;
                        if (rad <= 0) throw new RpcException(400, "radius_m debe ser mayor que 0.");
                        curves.Add(Arc.Create(m, rad, 0, Math.PI, r, u)); curves.Add(Arc.Create(m, rad, Math.PI, 2 * Math.PI, r, u));
                    }
                    else if (c.TryGetProperty("mid", out var mi)) curves.Add(Arc.Create(Pt2(c.GetProperty("start")), Pt2(c.GetProperty("end")), Pt2(mi)));
                    else curves.Add(Line.CreateBound(Pt2(c.GetProperty("start")), Pt2(c.GetProperty("end"))));
                }
                catch (RpcException) { throw; }
                catch (Exception ex) { throw new RpcException(400, "curves[" + n + "]: " + ex.Message); }
                n++;
            }
            return InTransaction(doc, "Claude MCP: draw_detail_lines", () =>
            {
                GraphicsStyle gs = null; var made = new List<long>();
                foreach (var c in curves)
                {
                    var dc = doc.Create.NewDetailCurve(view, c);
                    if (style != null)
                    {
                        if (gs == null)
                        {
                            var opts = dc.GetLineStyleIds().Select(doc.GetElement).OfType<GraphicsStyle>().ToList();
                            gs = opts.FirstOrDefault(s => string.Equals(s.Name, style, StringComparison.OrdinalIgnoreCase))
                                 ?? throw new RpcException(400, "No hay un estilo de linea '" + style + "'. Disponibles: " + string.Join(", ", opts.Select(s => s.Name).Take(40)));
                        }
                        dc.LineStyle = gs;
                    }
                    made.Add(dc.Id.Value);
                }
                return new Dictionary<string, object> { ["view"] = view.Name, ["count"] = made.Count, ["ids"] = made };
            });
        }

        private static double GetDouble0(JsonElement p, string k) =>
            p.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : throw new RpcException(400, "Falta '" + k + "'.");
    }
}
