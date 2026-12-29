// RevitMcp: rejillas y cotas entre rejillas, parametros de proyecto, vinculos RVT, duplicar vistas y plantillas de vista.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMcp
{
    internal static partial class Tools
    {
        // ---------------------------------------------------------------- rejillas
        private static object CreateGrid(Document doc, JsonElement p)
        {
            var a = GetPoint(p, "start", 0); var b = GetPoint(p, "end", 0);
            if (a.DistanceTo(b) < 0.1) throw new RpcException(400, "La rejilla es demasiado corta.");
            string name = OptStr(p, "name");
            if (name != null && new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una rejilla llamada '" + name + "'.");
            return InTransaction(doc, "Claude MCP: create_grid", () =>
            {
                var g = Grid.Create(doc, Line.CreateBound(a, b));
                if (name != null) g.Name = name;
                return new Dictionary<string, object> { ["id"] = g.Id.Value, ["name"] = g.Name };
            });
        }

        private static object DimensionGrids(Document doc, ViewPlan view, Grid ga, Grid gb, double offFt)
        {
            var la = ga.Curve as Line; var lb = gb.Curve as Line;
            if (la == null || lb == null) throw new RpcException(400, "Solo rejillas rectas.");
            if (la.Direction.CrossProduct(lb.Direction).GetLength() > 1e-3) throw new RpcException(400, "Las rejillas no son paralelas.");
            double z = view.GenLevel?.Elevation ?? 0;
            var ma = la.Evaluate(0.5, true); var pr = lb.Project(ma);
            var shift = la.Direction * offFt;
            var line = Line.CreateBound(new XYZ(ma.X, ma.Y, z) + shift, new XYZ(pr.XYZPoint.X, pr.XYZPoint.Y, z) + shift);
            return InTransaction(doc, "Claude MCP: create_dimension", () =>
            {
                var arr = new ReferenceArray(); arr.Append(new Reference(ga)); arr.Append(new Reference(gb));
                var dim = doc.Create.NewDimension(view, line, arr);
                doc.Regenerate();
                return new Dictionary<string, object> { ["id"] = dim.Id.Value, ["value_m"] = Math.Round((dim.Value ?? 0) * FtToM, 4), ["text"] = dim.ValueString, ["between"] = "rejillas" };
            });
        }

        // ---------------------------------------------------------------- parametros de proyecto
        private static object AddProjectParameter(Document doc, JsonElement p)
        {
            string name = GetString(p, "name").Trim();
            if (name.Length > 60 || name.IndexOfAny(new[] { '\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~', '\t', '\n', '\r' }) >= 0)
                throw new RpcException(400, "name invalido (max. 60 caracteres, sin \\ : { } [ ] | ; < > ? ` ~).");
            string kind = (OptStr(p, "type") ?? "text").ToLowerInvariant();
            ForgeTypeId spec;
            switch (kind)
            {
                case "text": spec = SpecTypeId.String.Text; break;
                case "integer": spec = SpecTypeId.Int.Integer; break;
                case "number": spec = SpecTypeId.Number; break;
                case "length": spec = SpecTypeId.Length; break;
                case "yesno": spec = SpecTypeId.Boolean.YesNo; break;
                default: throw new RpcException(400, "type: text, integer, number, length o yesno.");
            }
            bool perType = string.Equals(OptStr(p, "applies_to"), "type", StringComparison.OrdinalIgnoreCase);
            if (!p.TryGetProperty("categories", out var cats) || cats.ValueKind != JsonValueKind.Array || cats.GetArrayLength() == 0 || cats.GetArrayLength() > 20)
                throw new RpcException(400, "'categories' debe ser una lista de 1 a 20 categorias.");
            var catSet = doc.Application.Create.NewCategorySet();
            foreach (var cn in cats.EnumerateArray())
            {
                if (cn.ValueKind != JsonValueKind.String) throw new RpcException(400, "Cada categoria debe ser texto.");
                var bic = ResolveCategory(cn.GetString());
                var cat = Category.GetCategory(doc, bic) ?? throw new RpcException(400, "Categoria no disponible: " + cn.GetString());
                if (!cat.AllowsBoundParameters) throw new RpcException(400, "La categoria '" + cat.Name + "' no admite parametros de proyecto.");
                catSet.Insert(cat);
            }
            var it = doc.ParameterBindings.ForwardIterator();
            while (it.MoveNext()) if (string.Equals(it.Key.Name, name, StringComparison.OrdinalIgnoreCase))
                    throw new RpcException(400, "Ya existe un parametro de proyecto llamado '" + name + "'.");

            var app = doc.Application;
            string oldFile = app.SharedParametersFilename;
            string tmp = Path.Combine(Log.Dir, "shared_parameters_mcp.txt");
            Directory.CreateDirectory(Log.Dir);
            if (!File.Exists(tmp))
                File.WriteAllText(tmp, "# This is a Revit shared parameter file.\r\n# Do not edit manually.\r\n*META\tVERSION\tMINVERSION\r\nMETA\t2\t1\r\n*GROUP\tID\tNAME\r\n*PARAM\tGUID\tNAME\tDATATYPE\tDATACATEGORY\tGROUP\tVISIBLE\tDESCRIPTION\tUSERMODIFIABLE\tHIDEWHENNOVALUE\r\n", Encoding.Unicode);
            try
            {
                app.SharedParametersFilename = tmp;     // se restaura SIEMPRE al terminar
                var file = app.OpenSharedParameterFile() ?? throw new RpcException(500, "No se pudo abrir el archivo de parametros compartidos temporal.");
                var group = file.Groups.get_Item("MCP") ?? file.Groups.Create("MCP");
                var existing = group.Definitions.get_Item(name);
                if (existing != null && !existing.GetDataType().Equals(spec))
                {
                    // Mismo nombre ya usado antes con otro tipo de dato: reutilizarlo daria en silencio el tipo anterior.
                    group = file.Groups.get_Item("MCP " + kind) ?? file.Groups.Create("MCP " + kind);
                    existing = group.Definitions.get_Item(name);
                }
                var def = existing ?? group.Definitions.Create(new ExternalDefinitionCreationOptions(name, spec));
                return InTransaction(doc, "Claude MCP: add_project_parameter", () =>
                {
                    Binding binding = perType ? (Binding)app.Create.NewTypeBinding(catSet) : app.Create.NewInstanceBinding(catSet);
                    if (!doc.ParameterBindings.Insert(def, binding, GroupTypeId.Data))
                        throw new RpcException(400, "Revit no pudo crear el parametro '" + name + "'.");
                    return new Dictionary<string, object> { ["name"] = name, ["type"] = kind, ["applies_to"] = perType ? "type" : "instance", ["categories"] = cats.EnumerateArray().Select(x => x.GetString()).ToList(),
                        ["note"] = "Ya puedes usarlo con set_parameter y en tablas (list_schedule_fields)." };
                });
            }
            finally { try { app.SharedParametersFilename = oldFile ?? ""; } catch { } }
        }

        // ---------------------------------------------------------------- vinculos RVT
        private static object ListLinks(Document doc)
        {
            var types = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>().ToList();
            var insts = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>().ToList();
            return new Dictionary<string, object>
            {
                ["links"] = types.Select(t => new Dictionary<string, object>
                {
                    ["type_id"] = t.Id.Value, ["name"] = t.Name, ["status"] = t.GetLinkedFileStatus().ToString(),
                    ["instances"] = insts.Where(i => i.GetTypeId() == t.Id).Select(i => i.Id.Value).ToList(),
                }).ToList(),
            };
        }

        private static object LinkRevitFile(Document doc, JsonElement p)
        {
            var path = RequirePath(p, "path", ".rvt");
            if (!File.Exists(path)) throw new RpcException(400, "No existe el archivo: " + path);
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(doc.PathName ?? ""), StringComparison.OrdinalIgnoreCase)) throw new RpcException(400, "No se puede vincular un proyecto consigo mismo.");
            return InTransaction(doc, "Claude MCP: link_revit_file", () =>
            {
                var res = RevitLinkType.Create(doc, ModelPathUtils.ConvertUserVisiblePathToModelPath(path), new RevitLinkOptions(false));
                if (res.LoadResult != LinkLoadResultType.LinkLoaded) throw new RpcException(400, "Revit no pudo cargar el vinculo: " + res.LoadResult);
                var inst = RevitLinkInstance.Create(doc, res.ElementId, ImportPlacement.Origin);
                return new Dictionary<string, object> { ["type_id"] = res.ElementId.Value, ["instance_id"] = inst.Id.Value, ["name"] = inst.Name,
                    ["note"] = "El archivo vinculado solo se lee; no se modifica." };
            });
        }

        // ---------------------------------------------------------------- vistas
        private static object DuplicateView(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view is ViewSheet || view.IsTemplate) throw new RpcException(400, "Esa vista no se puede duplicar.");
            string mode = (OptStr(p, "mode") ?? "duplicate").ToLowerInvariant();
            ViewDuplicateOption opt;
            switch (mode)
            {
                case "duplicate": opt = ViewDuplicateOption.Duplicate; break;
                case "with_detailing": opt = ViewDuplicateOption.WithDetailing; break;
                case "dependent": opt = ViewDuplicateOption.AsDependent; break;
                default: throw new RpcException(400, "mode: duplicate, with_detailing o dependent.");
            }
            string name = OptStr(p, "name");
            if (name != null && new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una vista llamada '" + name + "'.");
            if (!view.CanViewBeDuplicated(opt)) throw new RpcException(400, "Esa vista no admite el modo '" + mode + "'.");
            return InTransaction(doc, "Claude MCP: duplicate_view", () =>
            {
                var id = view.Duplicate(opt);
                var nv = (View)doc.GetElement(id);
                if (name != null) nv.Name = name;
                return new Dictionary<string, object> { ["id"] = id.Value, ["name"] = nv.Name, ["from"] = view.Name, ["mode"] = mode };
            });
        }

        private static object ListViewTemplates(Document doc, JsonElement p)
        {
            var list = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Where(v => v.IsTemplate).OrderBy(v => v.Name)
                .Select(v => new Dictionary<string, object> { ["id"] = v.Id.Value, ["name"] = v.Name, ["type"] = v.ViewType.ToString() }).ToList();
            return new Dictionary<string, object> { ["total"] = list.Count, ["templates"] = list.Take(Limit(p)).ToList() };
        }

        private static object ApplyViewTemplate(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            var tpl = GetElement(doc, GetLong(p, "template_id")) as View;
            if (tpl == null || !tpl.IsTemplate) throw new RpcException(400, "template_id no es una plantilla de vista (list_view_templates).");
            bool Plan(ViewType v) => v == ViewType.FloorPlan || v == ViewType.EngineeringPlan || v == ViewType.AreaPlan;
            bool sameKind = view.ViewType == tpl.ViewType || (Plan(view.ViewType) && Plan(tpl.ViewType));
            if (view.IsTemplate || !sameKind || !view.IsValidViewTemplate(tpl.Id))
                throw new RpcException(400, "La plantilla '" + tpl.Name + "' (" + tpl.ViewType + ") no es valida para la vista '" + view.Name + "' (" + view.ViewType + "): usa una plantilla del mismo tipo (list_view_templates).");
            return InTransaction(doc, "Claude MCP: apply_view_template", () =>
            {
                view.ViewTemplateId = tpl.Id;
                return new Dictionary<string, object> { ["view"] = view.Name, ["template"] = tpl.Name };
            });
        }
    }
}
