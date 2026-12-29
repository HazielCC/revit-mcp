// RevitMcp: tipos de muro/piso con VARIAS capas, patrones de relleno y notas de texto (punto 1: cortes constructivos y anotacion).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static MaterialFunctionAssignment LayerFunction(string f)
        {
            switch ((f ?? "structure").ToLowerInvariant())
            {
                case "structure": return MaterialFunctionAssignment.Structure;
                case "substrate": return MaterialFunctionAssignment.Substrate;
                case "insulation": return MaterialFunctionAssignment.Insulation;
                case "finish1": return MaterialFunctionAssignment.Finish1;
                case "finish2": return MaterialFunctionAssignment.Finish2;
                case "membrane": return MaterialFunctionAssignment.Membrane;
                default: throw new RpcException(400, "function invalida: structure, substrate, insulation, finish1, finish2 o membrane.");
            }
        }

        /// <summary>Capas de fuera hacia dentro (muro) o de arriba hacia abajo (piso).</summary>
        private static object CreateLayeredType(Document doc, JsonElement p)
        {
            string kind = (OptStr(p, "category") ?? "wall").ToLowerInvariant();
            string name = GetString(p, "name").Trim();
            if (!p.TryGetProperty("layers", out var la) || la.ValueKind != JsonValueKind.Array || la.GetArrayLength() < 1 || la.GetArrayLength() > 12)
                throw new RpcException(400, "'layers' debe ser una lista de 1 a 12 capas {material, thickness_mm, function?}.");
            var spec = new List<(Material mat, double ft, MaterialFunctionAssignment fn)>();
            foreach (var l in la.EnumerateArray())
            {
                if (l.ValueKind != JsonValueKind.Object) throw new RpcException(400, "Cada capa debe ser un objeto.");
                double mm = OptNum(l, "thickness_mm", -1);
                var fn = LayerFunction(OptStr(l, "function"));
                if (fn != MaterialFunctionAssignment.Membrane && (mm < 1 || mm > 5000)) throw new RpcException(400, "thickness_mm de cada capa: 1 a 5000.");
                if (fn == MaterialFunctionAssignment.Membrane) mm = 0;
                spec.Add((FindMaterial(doc, l), mm / 304.8, fn));
            }
            if (!spec.Any(s => s.fn == MaterialFunctionAssignment.Structure))
                throw new RpcException(400, "Debe haber al menos una capa con function 'structure' (el nucleo).");
            ElementType baseType;
            if (kind == "wall") baseType = OptStr(p, "base_type") != null ? FindNamed<WallType>(doc, OptStr(p, "base_type"), "el tipo de muro base")
                    : new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(t => t.Kind == WallKind.Basic) ?? throw new RpcException(400, "No hay tipos de muro basicos.");
            else if (kind == "floor") baseType = OptStr(p, "base_type") != null ? FindNamed<FloorType>(doc, OptStr(p, "base_type"), "el tipo de piso base")
                    : new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault() ?? throw new RpcException(400, "No hay tipos de piso.");
            else throw new RpcException(400, "category: wall o floor.");
            if (new FilteredElementCollector(doc).OfClass(baseType.GetType()).Cast<ElementType>().Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe un tipo llamado '" + name + "'.");
            return InTransaction(doc, "Claude MCP: create_layered_type", () =>
            {
                var nt = baseType.Duplicate(name);
                var cs = nt is WallType w0 ? w0.GetCompoundStructure() : ((FloorType)nt).GetCompoundStructure();
                cs.SetLayers(spec.Select(s => new CompoundStructureLayer(s.ft, s.fn, s.mat.Id)).ToList());
                if (nt is WallType w1) w1.SetCompoundStructure(cs); else ((FloorType)nt).SetCompoundStructure(cs);
                double total = spec.Sum(s => s.ft) * 304.8;
                return new Dictionary<string, object> { ["id"] = nt.Id.Value, ["name"] = name, ["category"] = kind, ["layers"] = spec.Count, ["total_thickness_mm"] = Math.Round(total, 1) };
            });
        }

        private static FillPatternElement FindFillPattern(Document doc, string name, bool drafting)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().ToList();
            var named = all.Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 0) throw new RpcException(400, "No existe el patron '" + name + "' (list_fill_patterns).");
            var target = drafting ? FillPatternTarget.Drafting : FillPatternTarget.Model;
            return named.FirstOrDefault(f => f.GetFillPattern().Target == target) ?? named[0];
        }

        private static object ListFillPatterns(Document doc, JsonElement p)
        {
            string q = OptStr(p, "query");
            var all = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
                .Where(f => q == null || f.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(f => f.Name).ToList();
            return new Dictionary<string, object>
            {
                ["total"] = all.Count,
                ["patterns"] = all.Take(Limit(p)).Select(f => { var fp = f.GetFillPattern(); return new Dictionary<string, object> { ["id"] = f.Id.Value, ["name"] = f.Name, ["target"] = fp.Target.ToString(), ["solid"] = fp.IsSolidFill }; }).ToList(),
            };
        }

        private static object CreateTextNote(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            if (view is ViewSchedule || view.IsTemplate) throw new RpcException(400, "En esa vista no se pueden crear notas de texto.");
            string text = GetString(p, "text");
            if (text.Length > 2000) throw new RpcException(400, "text: maximo 2000 caracteres.");
            var pt = GetPoint(p, "point", 0);
            XYZ at;
            if (view is ViewPlan vp) at = new XYZ(pt.X, pt.Y, vp.GenLevel != null ? vp.GenLevel.Elevation : 0);
            else at = view.Origin + view.RightDirection * pt.X + view.UpDirection * pt.Y;   // cortes/alzados: coordenadas de la vista
            var typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.TextNoteType);
            if (typeId == ElementId.InvalidElementId) throw new RpcException(400, "El proyecto no tiene tipo de nota de texto.");
            double size = OptNum(p, "size_mm", 0), width = OptNum(p, "width_mm", 0), rot = OptNum(p, "rotation_deg", 0);
            if (size != 0 && (size < .5 || size > 50)) throw new RpcException(400, "size_mm: 0.5 a 50 (tamano en papel).");
            if (width != 0 && (width < 1 || width > 1000)) throw new RpcException(400, "width_mm: 1 a 1000 (ancho en papel).");
            string align = OptStr(p, "align") ?? "left";
            var ha = align == "center" ? HorizontalTextAlignment.Center : align == "right" ? HorizontalTextAlignment.Right : HorizontalTextAlignment.Left;
            bool bold = p.TryGetProperty("bold", out var bv) && bv.ValueKind == JsonValueKind.True;
            return InTransaction(doc, "Claude MCP: create_text_note", () =>
            {
                if (size > 0 || bold) typeId = TextTypeFor(doc, typeId, size, bold);
                var opts = new TextNoteOptions(typeId) { HorizontalAlignment = ha, Rotation = rot * Math.PI / 180, KeepRotatedTextReadable = false };
                var tn = width > 0 ? TextNote.Create(doc, view.Id, at, width / 304.8, text, opts) : TextNote.Create(doc, view.Id, at, text, opts);
                return new Dictionary<string, object> { ["id"] = tn.Id.Value, ["view"] = view.Name, ["text"] = text };
            });
        }

        /// <summary>Tipo de nota "MCP 2.0 mm": copia del tipo por defecto con ese tamano en papel, fondo transparente y sin recuadro.</summary>
        private static ElementId TextTypeFor(Document doc, ElementId baseId, double mm, bool bold)
        {
            var b = (TextNoteType)doc.GetElement(baseId);
            if (mm <= 0) mm = b.get_Parameter(BuiltInParameter.TEXT_SIZE).AsDouble() * 304.8;
            string name = "MCP " + mm.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + " mm" + (bold ? " negrita" : "");
            var have = new FilteredElementCollector(doc).OfClass(typeof(TextNoteType)).FirstOrDefault(t => t.Name == name);
            if (have != null) return have.Id;
            var n = b.Duplicate(name);
            void Set(BuiltInParameter k, int v) { var q = n.get_Parameter(k); if (q != null && !q.IsReadOnly) q.Set(v); }
            n.get_Parameter(BuiltInParameter.TEXT_SIZE).Set(mm / 304.8);
            Set(BuiltInParameter.TEXT_STYLE_BOLD, bold ? 1 : 0); Set(BuiltInParameter.TEXT_BACKGROUND, 1); Set(BuiltInParameter.TEXT_BOX_VISIBILITY, 0);
            return n.Id;
        }
    }
}
