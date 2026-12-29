// RevitMcp: entrega de documentacion (punto 2): export_document (PDF/DWG/IFC) y layout_sheet (colocar varias vistas en una lamina).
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
        private static string SafeFileName(string s)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.');
            return s.Length == 0 ? "export" : (s.Length > 80 ? s.Substring(0, 80) : s);
        }

        private static object ExportDocument(Document doc, JsonElement p)
        {
            string fmt = (OptStr(p, "format") ?? "").ToLowerInvariant();
            if (fmt != "pdf" && fmt != "dwg" && fmt != "ifc") throw new RpcException(400, "format: pdf, dwg o ifc.");
            string name = SafeFileName(OptStr(p, "name") ?? (string.IsNullOrEmpty(doc.Title) ? "proyecto" : doc.Title));
            string dir = Path.Combine(Log.Dir, "exports", "documentos");   // ~/.revit-mcp/exports/documentos
            Directory.CreateDirectory(dir);
            var before = Directory.GetFiles(dir).ToDictionary(f => f, f => File.GetLastWriteTimeUtc(f), StringComparer.OrdinalIgnoreCase);
            var views = new List<ElementId>();
            if (fmt != "ifc")
            {
                if (p.TryGetProperty("view_ids", out _)) foreach (var id in GetIds(p, "view_ids", 100))
                    {
                        var v = GetElement(doc, id) as View ?? throw new RpcException(400, "view_ids contiene un id que no es una vista: " + id);
                        if (v.IsTemplate) throw new RpcException(400, "'" + v.Name + "' es una plantilla de vista.");
                        views.Add(v.Id);
                    }
                else
                {
                    views = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Take(100).Select(s => s.Id).ToList();
                    if (views.Count == 0 && doc.ActiveView != null) views.Add(doc.ActiveView.Id);
                }
                if (views.Count == 0) throw new RpcException(400, "No hay laminas ni vistas que exportar; indica view_ids.");
            }
            bool ok;
            if (fmt == "pdf")
            {
                var o = new PDFExportOptions { FileName = name, Combine = !(p.TryGetProperty("combine", out var cb) && cb.ValueKind == JsonValueKind.False), ColorDepth = ColorDepthType.Color, RasterQuality = RasterQualityType.Medium };
                ok = doc.Export(dir, views, o);
            }
            else if (fmt == "dwg")
            {
                var o = new DWGExportOptions { MergedViews = true };
                ok = doc.Export(dir, name, views, o);
            }
            else
            {
                var o = new IFCExportOptions();
                using (var tx = new Transaction(doc, "Claude MCP: export_document ifc"))   // el exportador IFC exige una transaccion abierta; se descarta
                {
                    tx.Start();
                    try { ok = doc.Export(dir, name, o); } finally { tx.RollBack(); }
                }
            }
            var files = Directory.GetFiles(dir).Where(f => !before.TryGetValue(f, out var was) || File.GetLastWriteTimeUtc(f) != was).Select(f => new Dictionary<string, object> { ["path"] = f, ["size_kb"] = (int)(new FileInfo(f).Length / 1024) }).ToList();
            if (!ok || files.Count == 0) throw new RpcException(500, "Revit no genero el archivo " + fmt.ToUpperInvariant() + ".");
            return new Dictionary<string, object> { ["format"] = fmt, ["files"] = files, ["folder"] = dir, ["views"] = views.Count };
        }

        private static object LayoutSheet(Document doc, JsonElement p)
        {
            var sheet = GetElement(doc, GetLong(p, "sheet_id")) as ViewSheet ?? throw new RpcException(400, "sheet_id no es una lamina.");
            var ids = GetIds(p, "view_ids", 24);
            int cols = (int)OptNum(p, "columns", Math.Ceiling(Math.Sqrt(ids.Count)));
            if (cols < 1 || cols > 6) throw new RpcException(400, "columns: 1 a 6.");
            double margin = OptNum(p, "margin_mm", 20) / 304.8;
            var views = new List<View>();
            foreach (var id in ids)
            {
                var v = GetElement(doc, id) as View ?? throw new RpcException(400, "view_ids contiene un id que no es una vista: " + id);
                if (!Viewport.CanAddViewToSheet(doc, sheet.Id, v.Id)) throw new RpcException(400, "La vista '" + v.Name + "' no se puede colocar en esta lamina (ya esta en otra lamina o no es compatible).");
                views.Add(v);
            }
            var o = sheet.Outline;   // UV en pies
            double w = o.Max.U - o.Min.U, h = o.Max.V - o.Min.V;
            int rows = (int)Math.Ceiling(views.Count / (double)cols);
            double cw = (w - 2 * margin) / cols, ch = (h - 2 * margin) / rows;
            return InTransaction(doc, "Claude MCP: layout_sheet", () =>
            {
                var placed = new List<object>();
                for (int i = 0; i < views.Count; i++)
                {
                    int r = i / cols, c = i % cols;
                    var pt = new XYZ(o.Min.U + margin + cw * (c + 0.5), o.Max.V - margin - ch * (r + 0.5), 0);
                    var vp = Viewport.Create(doc, sheet.Id, views[i].Id, pt);
                    placed.Add(new Dictionary<string, object> { ["viewport_id"] = vp.Id.Value, ["view"] = views[i].Name, ["cell"] = new[] { r + 1, c + 1 } });
                }
                return new Dictionary<string, object> { ["sheet"] = sheet.Name, ["placed"] = placed, ["note"] = "Si una vista no cabe en su celda, cambia su escala (set_parameter 'View Scale') o usa menos vistas por lamina." };
            });
        }
    }
}
