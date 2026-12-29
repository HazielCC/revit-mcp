// RevitMcp: materiales (list_materials, create_material) y tipos de muro/piso de una sola capa con material.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;

namespace RevitMcp
{
    internal static partial class Tools
    {
        private static Material FindMaterial(Document doc, JsonElement p)
        {
            if (p.TryGetProperty("material_id", out var mi) && mi.ValueKind == JsonValueKind.Number)
                return doc.GetElement(new ElementId(mi.GetInt64())) as Material ?? throw new RpcException(400, "material_id no es un material (list_materials).");
            var name = OptStr(p, "material") ?? throw new RpcException(400, "Indica 'material' (nombre) o 'material_id'.");
            return new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                .FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new RpcException(400, "No existe el material '" + name + "' (list_materials / create_material).");
        }

        private static object ListMaterials(Document doc, JsonElement p)
        {
            string q = OptStr(p, "query");
            var all = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                .Where(m => q == null || m.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).OrderBy(m => m.Name).ToList();
            return new Dictionary<string, object>
            {
                ["total"] = all.Count,
                ["materials"] = all.Take(Limit(p)).Select(m => new Dictionary<string, object>
                {
                    ["id"] = m.Id.Value, ["name"] = m.Name, ["class"] = m.MaterialClass,
                    ["color"] = m.Color != null && m.Color.IsValid ? new[] { (int)m.Color.Red, (int)m.Color.Green, (int)m.Color.Blue } : null,
                    ["transparency"] = m.Transparency,
                }).ToList(),
            };
        }

        private static object CreateMaterial(Document doc, JsonElement p)
        {
            string name = GetString(p, "name").Trim();
            if (name.Length == 0 || name.Length > 80 || name.IndexOfAny(new[] { '\\', ':', '{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~' }) >= 0)
                throw new RpcException(400, "name invalido (1-80 caracteres, sin \\ : { } [ ] | ; < > ? ` ~).");
            var existing = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
            bool update = p.TryGetProperty("update", out var upd) && upd.ValueKind == JsonValueKind.True;
            if (existing != null && !update)
                throw new RpcException(400, "Ya existe un material llamado '" + name + "' (usa update:true para modificarlo).");
            if (!p.TryGetProperty("color", out var c) || c.ValueKind != JsonValueKind.Array || c.GetArrayLength() != 3)
                throw new RpcException(400, "'color' debe ser [r, g, b] (0-255).");
            var rgb = c.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? x.GetInt32() : -1).ToArray();
            if (rgb.Any(v => v < 0 || v > 255)) throw new RpcException(400, "'color' debe ser [r, g, b] con enteros 0-255.");
            int transp = (int)OptNum(p, "transparency", existing?.Transparency ?? 0); int shin = (int)OptNum(p, "shininess", existing?.Shininess ?? 50); int smooth = (int)OptNum(p, "smoothness", existing?.Smoothness ?? 50);   // update: lo no indicado se conserva
            if (transp < 0 || transp > 100 || shin < 0 || shin > 128 || smooth < 0 || smooth > 100) throw new RpcException(400, "transparency 0-100, shininess 0-128, smoothness 0-100.");
            return InTransaction(doc, "Claude MCP: create_material", () =>
            {
                var id = existing != null ? existing.Id : Material.Create(doc, name);
                var m = (Material)doc.GetElement(id);
                m.Color = new Color((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);
                try   // relleno solido de color en cortes y superficies: las capas se distinguen en los cortes
                {
                    var solid = new FilteredElementCollector(doc).OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>().FirstOrDefault(f => f.GetFillPattern().IsSolidFill);
                    var cutP = OptStr(p, "cut_pattern") != null ? FindFillPattern(doc, OptStr(p, "cut_pattern"), true) : solid;
                    var surfP = OptStr(p, "surface_pattern") != null ? FindFillPattern(doc, OptStr(p, "surface_pattern"), false) : solid;
                    if (cutP != null) { m.CutForegroundPatternId = cutP.Id; m.CutForegroundPatternColor = m.Color; }
                    if (surfP != null) { m.SurfaceForegroundPatternId = surfP.Id; m.SurfaceForegroundPatternColor = m.Color; }
                }
                catch (RpcException) { throw; }   // patron inexistente: avisar en vez de ignorarlo en silencio
                catch { }
                m.Transparency = transp; m.Shininess = shin; m.Smoothness = smooth;
                try { m.UseRenderAppearanceForShading = false; } catch { }
                var cls = OptStr(p, "material_class"); if (cls != null) m.MaterialClass = cls;
                return new Dictionary<string, object> { ["id"] = id.Value, ["name"] = name, ["color"] = rgb };
            });
        }

        private static object CreateTypeWithMaterial(Document doc, JsonElement p)
        {
            string kind = (OptStr(p, "category") ?? "wall").ToLowerInvariant();
            string name = GetString(p, "name").Trim();
            double mm = OptNum(p, "thickness_mm", 200);
            if (mm < 1 || mm > 5000) throw new RpcException(400, "thickness_mm debe estar entre 1 y 5000.");
            var mat = FindMaterial(doc, p);
            ElementType baseType;
            if (kind == "wall") baseType = OptStr(p, "base_type") != null ? FindNamed<WallType>(doc, OptStr(p, "base_type"), "el tipo de muro base")
                    : new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(t => t.Kind == WallKind.Basic) ?? throw new RpcException(400, "No hay tipos de muro basicos.");
            else if (kind == "floor") baseType = OptStr(p, "base_type") != null ? FindNamed<FloorType>(doc, OptStr(p, "base_type"), "el tipo de piso base")
                    : new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault() ?? throw new RpcException(400, "No hay tipos de piso.");
            else throw new RpcException(400, "category: wall o floor.");
            if (new FilteredElementCollector(doc).OfClass(baseType.GetType()).Cast<ElementType>().Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe un tipo llamado '" + name + "'.");
            return InTransaction(doc, "Claude MCP: create_type_with_material", () =>
            {
                var nt = baseType.Duplicate(name);
                var layer = new CompoundStructureLayer(mm / 304.8, MaterialFunctionAssignment.Structure, mat.Id);
                var cs = nt is WallType wt0 ? wt0.GetCompoundStructure() : ((FloorType)nt).GetCompoundStructure();
                cs.SetLayers(new List<CompoundStructureLayer> { layer });     // conserva EndCap y demas condiciones del tipo
                if (nt is WallType wt) wt.SetCompoundStructure(cs); else ((FloorType)nt).SetCompoundStructure(cs);
                return new Dictionary<string, object> { ["id"] = nt.Id.Value, ["name"] = name, ["category"] = kind, ["material"] = mat.Name, ["thickness_mm"] = mm,
                    ["note"] = "Usalo con create_wall / create_wall_loop ('wall_type') o create_floor ('floor_type')." };
            });
        }

        private static object SetViewStyle(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            string st = GetString(p, "style").ToLowerInvariant();
            DisplayStyle ds;
            switch (st)
            {
                case "wireframe": ds = DisplayStyle.Wireframe; break;
                case "hidden_line": ds = DisplayStyle.HLR; break;
                case "shaded": ds = DisplayStyle.Shading; break;
                case "consistent_colors": ds = DisplayStyle.FlatColors; break;
                case "realistic": ds = DisplayStyle.Realistic; break;
                default: throw new RpcException(400, "style: wireframe, hidden_line, shaded, consistent_colors o realistic.");
            }
            return InTransaction(doc, "Claude MCP: set_view_style", () =>
            {
                try { view.DisplayStyle = ds; } catch (Exception e) { throw new RpcException(400, "Esa vista no admite el estilo '" + st + "': " + e.Message); }
                return new Dictionary<string, object> { ["view"] = view.Name, ["style"] = st };
            });
        }

        private static object CreateView3D(Document doc, JsonElement p)
        {
            string name = OptStr(p, "name") ?? "3D Claude";
            if (new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Any(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una vista llamada '" + name + "'.");
            double dx = -1, dy = -1, dz = -0.7;
            if (p.TryGetProperty("direction", out var d) && d.ValueKind == JsonValueKind.Array)
            {
                if (d.GetArrayLength() != 3 || d.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.Number)) throw new RpcException(400, "'direction' debe ser [x, y, z].");
                dx = d[0].GetDouble(); dy = d[1].GetDouble(); dz = d[2].GetDouble();
            }
            var fwd = new XYZ(dx, dy, dz);
            if (fwd.GetLength() < 1e-6) throw new RpcException(400, "'direction' no puede ser cero.");
            fwd = fwd.Normalize();
            var vft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.ThreeDimensional)
                ?? throw new RpcException(400, "El proyecto no tiene tipo de vista 3D.");
            DisplayStyle? ds = null;
            var st = OptStr(p, "style");
            if (st != null)
            {
                switch (st.ToLowerInvariant())
                {
                    case "wireframe": ds = DisplayStyle.Wireframe; break;
                    case "hidden_line": ds = DisplayStyle.HLR; break;
                    case "shaded": ds = DisplayStyle.Shading; break;
                    case "consistent_colors": ds = DisplayStyle.FlatColors; break;
                    case "realistic": ds = DisplayStyle.Realistic; break;
                    default: throw new RpcException(400, "style: wireframe, hidden_line, shaded, consistent_colors o realistic.");
                }
            }
            return InTransaction(doc, "Claude MCP: create_view_3d", () =>
            {
                var v = View3D.CreateIsometric(doc, vft.Id);
                v.Name = name;
                var refUp = Math.Abs(fwd.Z) > 0.99 ? XYZ.BasisY : XYZ.BasisZ;
                var up = (refUp - fwd * refUp.DotProduct(fwd)).Normalize();
                v.SetOrientation(new ViewOrientation3D(new XYZ(0, 0, 0) - fwd * 100, up, fwd));
                if (ds != null) v.DisplayStyle = ds.Value;
                return new Dictionary<string, object> { ["id"] = v.Id.Value, ["name"] = v.Name, ["style"] = st };
            });
        }

        // ---------------------------------------------------------------- geometria libre (superficies, placas)
        private static object CreateMeshShape(Document doc, JsonElement p)
        {
            string name = GetString(p, "name").Trim();
            if (name.Length == 0 || name.Length > 80) throw new RpcException(400, "name: 1-80 caracteres.");
            if (!p.TryGetProperty("faces", out var faces) || faces.ValueKind != JsonValueKind.Array) throw new RpcException(400, "Falta 'faces'.");
            int nf = faces.GetArrayLength();
            if (nf < 1 || nf > 10000) throw new RpcException(400, "'faces' debe tener de 1 a 10000 caras por llamada.");
            bool solid = string.Equals(OptStr(p, "mode"), "solid", StringComparison.OrdinalIgnoreCase);
            ElementId defMat = ElementId.InvalidElementId;
            if (OptStr(p, "material") != null || p.TryGetProperty("material_id", out _)) defMat = FindMaterial(doc, p).Id;
            var perFace = new List<ElementId>();
            if (p.TryGetProperty("face_materials", out var fm) && fm.ValueKind == JsonValueKind.Array)
            {
                if (fm.GetArrayLength() != nf) throw new RpcException(400, "'face_materials' debe tener un elemento por cara.");
                var cache = new Dictionary<string, ElementId>();
                foreach (var x in fm.EnumerateArray())
                {
                    var key = x.ValueKind == JsonValueKind.String ? x.GetString() : null;
                    if (key == null) { perFace.Add(defMat); continue; }
                    if (!cache.TryGetValue(key, out var mid))
                    {
                        var mm = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => string.Equals(m.Name, key, StringComparison.OrdinalIgnoreCase))
                            ?? throw new RpcException(400, "No existe el material '" + key + "'.");
                        cache[key] = mid = mm.Id;
                    }
                    perFace.Add(mid);
                }
            }
            var polys = new List<List<XYZ>>();
            foreach (var f in faces.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Array || f.GetArrayLength() < 3 || f.GetArrayLength() > 12) throw new RpcException(400, "Cada cara necesita 3 a 12 vertices [x, y, z].");
                var pts = new List<XYZ>();
                foreach (var v in f.EnumerateArray())
                {
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() != 3 || v.EnumerateArray().Any(q => q.ValueKind != JsonValueKind.Number)) throw new RpcException(400, "Cada vertice debe ser [x, y, z] en metros.");
                    pts.Add(new XYZ(v[0].GetDouble() / FtToM, v[1].GetDouble() / FtToM, v[2].GetDouble() / FtToM));
                }
                polys.Add(pts);
            }
            return InTransaction(doc, "Claude MCP: create_mesh_shape", () =>
            {
                string stage = "inicio";
                try
                {
                    var b = new TessellatedShapeBuilder();
                    stage = "OpenConnectedFaceSet"; b.OpenConnectedFaceSet(solid);
                    int added = 0, skipped = 0; string firstErr = null;
                    stage = "AddFace";
                    for (int i = 0; i < polys.Count; i++)
                    {
                        try { b.AddFace(new TessellatedFace(polys[i], perFace.Count > 0 ? perFace[i] : defMat)); added++; }
                        catch (Exception fe) { skipped++; if (firstErr == null) firstErr = fe.Message; }
                    }
                    if (added == 0) throw new RpcException(400, "Ninguna cara es valida (planas, sin vertices repetidos): " + firstErr);
                    stage = "CloseConnectedFaceSet"; b.CloseConnectedFaceSet();
                    stage = "Build";
                    TessellatedShapeBuilderResult res = null; string lastBuildErr = null;
                    foreach (var tgt in new[] { solid ? TessellatedShapeBuilderTarget.Solid : TessellatedShapeBuilderTarget.Mesh, TessellatedShapeBuilderTarget.AnyGeometry, TessellatedShapeBuilderTarget.Mesh })
                    {
                        try { b.Target = tgt; b.Fallback = TessellatedShapeBuilderFallback.Mesh; b.Build(); res = b.GetBuildResult(); break; }
                        catch (Exception be) { lastBuildErr = tgt + ": " + be.Message; }
                    }
                    if (res == null) throw new RpcException(500, "TessellatedShapeBuilder.Build fallo con todas las variantes (" + lastBuildErr + "). Usa create_extruded_shapes.");
                    stage = "CreateElement"; var ds = DirectShape.CreateElement(doc, new ElementId(BuiltInCategory.OST_GenericModel));
                    stage = "SetShape"; ds.SetShape(res.GetGeometricalObjects());
                    stage = "Name"; try { ds.Name = name; } catch { }
                    return new Dictionary<string, object> { ["id"] = ds.Id.Value, ["name"] = name, ["faces"] = added, ["skipped"] = skipped, ["mode"] = solid ? "solid" : "mesh", ["outcome"] = res.Outcome.ToString(), ["first_error"] = firstErr };
                }
                catch (RpcException) { throw; }
                catch (Exception ex) { throw new RpcException(500, "create_mesh_shape fallo en '" + stage + "': " + ex.GetType().Name + ": " + ex.Message); }
            });
        }

        private static object SetElementsVisibility(Document doc, JsonElement p)
        {
            var view = GetElement(doc, GetLong(p, "view_id")) as View ?? throw new RpcException(400, "view_id no es una vista.");
            var ids = GetIds(p, "element_ids", 2000);
            bool visible = p.TryGetProperty("visible", out var vv) && vv.ValueKind == JsonValueKind.True;
            var ok = new List<ElementId>(); var skipped = new List<long>();
            foreach (var id in ids)
            {
                var eid = new ElementId(id); var el = doc.GetElement(eid);
                if (el == null || !el.CanBeHidden(view)) { skipped.Add(id); continue; }
                ok.Add(eid);
            }
            if (ok.Count == 0) throw new RpcException(400, "Ningun elemento se puede ocultar/mostrar en esa vista.");
            return InTransaction(doc, "Claude MCP: set_elements_visibility", () =>
            {
                if (visible) view.UnhideElements(ok); else view.HideElements(ok);
                return new Dictionary<string, object> { ["view"] = view.Name, ["visible"] = visible, ["changed"] = ok.Count, ["skipped"] = skipped };
            });
        }
    }
}
