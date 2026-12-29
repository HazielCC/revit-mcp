// RevitMcp: add-in de Revit 2025 que expone un puente por named pipe local para el servidor MCP.
//
//   Una linea JSON por conexion: {"method": "...", "params": {...}} -> {"ok": true, "result": ...}
//   Metodo "ping": comprobacion de vida que no toca la API de Revit.
//
// Sin dependencias externas: solo la API de Revit y el runtime .NET 8 que ya trae Revit 2025.
// La API de Revit solo puede usarse en su hilo principal: cada peticion se encola y se ejecuta
// dentro de un ExternalEvent.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace RevitMcp
{
    // ------------------------------------------------------------------ add-in
    public class App : IExternalApplication
    {
        private BridgeServer _server;

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                application.DialogBoxShowing += OnDialogBoxShowing;
                application.ControlledApplication.FailuresProcessing += OnFailuresProcessing;
                application.ControlledApplication.DocumentChanged += Tools.OnDocumentChangedGlobal;
                _server = new BridgeServer();
                _server.Start();
                Log.Write("Puente (named pipe) iniciado: " + _server.PipeName);
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                Log.Write("No se pudo iniciar: " + ex);
                TaskDialog.Show("Revit MCP", "No se pudo iniciar el puente local:\n" + ex.Message);
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            application.DialogBoxShowing -= OnDialogBoxShowing;
            application.ControlledApplication.FailuresProcessing -= OnFailuresProcessing;
            application.ControlledApplication.DocumentChanged -= Tools.OnDocumentChangedGlobal;
            _server?.Stop();
            return Result.Succeeded;
        }

        // Un dialogo modal de Revit bloquea el ExternalEvent (y por tanto el puente). Mientras se ejecuta
        // una tool, los dialogos de confirmacion se responden "No" (la opcion conservadora: no hacer el
        // extra / no guardar / cancelar) y se informa a Claude en "dialogs_dismissed".
        private const int IdNo = 7;

        // close_project(save=false) sobre el documento activo lanza el comando "Cerrar" de Revit, que ocurre
        // despues de la tool y pregunta "¿guardar cambios?": durante esta ventana corta se responde "No".
        public static long DiscardUntilTicks;

        // Red de seguridad global: un error no ignorable de Revit ("No es posible crear muro", etc.) abre un
        // dialogo modal que congela el puente. Durante una tool se revierte la transaccion sin dialogo, y el
        // mensaje se devuelve a Claude. Las advertencias se descartan.
        private static void OnFailuresProcessing(object sender, Autodesk.Revit.DB.Events.FailuresProcessingEventArgs e)
        {
            var job = RpcHandler.Current;
            if (job == null) return;                       // fallos ajenos a nuestras llamadas: no tocar
            try
            {
                var acc = e.GetFailuresAccessor();
                foreach (var m in acc.GetFailureMessages())
                {
                    if (m.GetSeverity() == FailureSeverity.Warning) { acc.DeleteWarning(m); continue; }
                    string d = m.GetDescriptionText();
                    lock (job.Failures) job.Failures.Add(d);
                    Log.Write("Fallo de Revit revertido: " + d);
                }
                if (acc.GetSeverity() >= FailureSeverity.Error)
                {
                    Log.Write("FailuresProcessing: error -> ProceedWithRollBack");
                    e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
                }
            }
            catch (Exception ex) { Log.Write("OnFailuresProcessing: " + ex.Message); }
        }

        private static void OnDialogBoxShowing(object sender, DialogBoxShowingEventArgs e)
        {
            var job = RpcHandler.Current;
            if (job == null)
            {
                if (DateTime.UtcNow.Ticks < Interlocked.Read(ref DiscardUntilTicks))
                {
                    // TaskDialog, MessageBox o el dialogo "Save File" de familias (DialogBoxShowingEventArgs a secas)
                    Log.Write("Dialogo de cierre respondido 'No' (close_project save=false): " + e.GetType().Name);
                    try { e.OverrideResult(IdNo); } catch (Exception ex) { Log.Write("OverrideResult: " + ex.Message); }
                }
                return;                                    // dialogo ajeno a nuestras llamadas: no tocar
            }
            string text = null;
            if (e is TaskDialogShowingEventArgs td) text = td.DialogId + ": " + td.Message;
            else if (e is MessageBoxShowingEventArgs mb) text = "MessageBox: " + mb.Message;
            else return;                                   // otros dialogos (archivos, etc.): no tocar
            job.Dialogs.Add(text);
            Log.Write("Dialogo respondido 'No': " + text);
            if (e is TaskDialogShowingEventArgs td2) td2.OverrideResult(IdNo);
            else ((MessageBoxShowingEventArgs)e).OverrideResult(IdNo);
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();
        internal static readonly string Dir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".revit-mcp");

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Dir);
                    var file = Path.Combine(Dir, "addin.log");
                    if (File.Exists(file) && new FileInfo(file).Length > 512 * 1024) File.Delete(file);
                    File.AppendAllText(file, DateTime.Now.ToString("s") + "  " + message + Environment.NewLine);
                }
            }
            catch { /* el log nunca debe romper nada */ }
        }
    }

    // ------------------------------------------------------------------ cola de trabajos
    internal sealed class RpcException : Exception
    {
        public int Status { get; }
        public RpcException(int status, string message) : base(message) { Status = status; }
    }

    internal sealed class Job
    {
        public string Method;
        public JsonElement Params;
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public readonly List<string> Dialogs = new List<string>();
        public readonly List<string> Failures = new List<string>();
        public readonly List<string> Guards = new List<string>();
        public readonly HashSet<long> Added = new HashSet<long>();
        public readonly HashSet<long> Modified = new HashSet<long>();
        public readonly HashSet<long> Deleted = new HashSet<long>();
        private bool _started, _cancelled;
        public bool Started { get { lock (this) return _started; } }
        /// <summary>El hilo de Revit reclama el trabajo; false si ya se cancelo.</summary>
        public bool TryStart() { lock (this) { if (_cancelled) return false; _started = true; return true; } }
        /// <summary>Cancela solo si aun no empezo; false = ya esta corriendo y terminara.</summary>
        public bool TryCancel() { lock (this) { if (_started) return false; _cancelled = true; return true; } }
        public object Result;
        public int Status = 200;
        public string Error;
    }

    internal sealed class RpcHandler : IExternalEventHandler
    {
        public readonly ConcurrentQueue<Job> Queue = new ConcurrentQueue<Job>();

        /// <summary>Trabajo en ejecucion (solo se lee/escribe en el hilo de Revit).</summary>
        public static Job Current;

        public void Execute(UIApplication app)
        {
            while (Queue.TryDequeue(out var job))
            {
                if (!job.TryStart()) { job.Done.Set(); continue; }
                Current = job;
                var revitApp = app.Application;
                // Informe de cambios + guardas: solo activos mientras corre la tool.
                // Las tools de ciclo de vida (abrir/crear/cerrar proyectos) guardan o cierran a proposito.
                bool lifecycle = Tools.IsLifecycle(job.Method);
                revitApp.DocumentChanged += OnDocumentChanged;
                if (!lifecycle)
                {
                    revitApp.DocumentSaving += OnPreEvent;
                    revitApp.DocumentSavingAs += OnPreEvent;
                    revitApp.DocumentClosing += OnPreEvent;
                }
                try { job.Result = Tools.Dispatch(app, job.Method, job.Params); }
                catch (RpcException ex) { job.Status = ex.Status; job.Error = ex.Message; }
                catch (Exception ex) { job.Status = 500; job.Error = ex.GetType().Name + ": " + ex.Message; }
                finally
                {
                    revitApp.DocumentChanged -= OnDocumentChanged;
                    if (!lifecycle)
                    {
                        revitApp.DocumentSaving -= OnPreEvent;
                        revitApp.DocumentSavingAs -= OnPreEvent;
                        revitApp.DocumentClosing -= OnPreEvent;
                    }
                    Current = null;
                    job.Done.Set();
                }
            }
        }

        private static void OnDocumentChanged(object sender, DocumentChangedEventArgs e)
        {
            var job = Current;
            if (job == null) return;
            if (e.Operation == UndoOperation.TransactionRolledBack || e.Operation == UndoOperation.TransactionGroupRolledBack) return;   // no cambio nada
            foreach (var id in e.GetAddedElementIds()) job.Added.Add(id.Value);
            foreach (var id in e.GetModifiedElementIds()) job.Modified.Add(id.Value);
            foreach (var id in e.GetDeletedElementIds()) job.Deleted.Add(id.Value);
        }

        // Una tool nunca debe guardar ni cerrar documentos: se cancela si Revit lo permite.
        private static void OnPreEvent(object sender, RevitAPIPreEventArgs e)
        {
            var job = Current;
            if (job == null || !e.Cancellable) return;
            e.Cancel();
            job.Guards.Add(e.GetType().Name + " cancelado");
        }

        public string GetName() { return "RevitMcp.RpcHandler"; }
    }

    // ------------------------------------------------------------------ puente: named pipe local
    //
    // Sin puerto TCP ni cortafuegos. El pipe solo admite al usuario actual de Windows y rechaza inicios
    // de sesion de red; esa ACL es la autenticacion (cualquier proceso del mismo usuario esta dentro de la
    // frontera de confianza). El nombre lleva un nonce aleatorio (no adivinable) y se publica en
    // ~/.revit-mcp/instances/<pid>.json para que el servidor MCP lo descubra.
    // Protocolo: una peticion JSON por linea y por conexion -> una respuesta JSON por linea.
    internal sealed class BridgeServer
    {
        private const int MaxInstances = 16;
        private const int MaxRequestBytes = 1000000;
        private const int IdleReadMs = 30000;
        private const int WaitMs = 25000;
        private const int SlowWaitMs = 170000;
        // Abrir, guardar, exportar o un lote grande pasan de 25 s en proyectos reales (misma lista que SLOW_TOOLS en Python).
        private static readonly HashSet<string> SlowMethods = new HashSet<string>
        {
            "open_project", "create_project", "close_project", "save_project", "backup_project", "create_family", "create_electrical_family", "create_titleblock_family", "create_pipe_wye_family", "create_pipe_network", "save_family",
            "load_family", "link_revit_file", "import_cad", "export_document", "export_view_image", "batch_execute",
            "create_mesh_shape", "review_model", "check_clashes", "snapshot_model", "compare_snapshots",
        };
        private const int BusyProbeMs = 1500;
        private const int MaxIdsInChangeSet = 200;

        private static readonly string InstancesDir = Path.Combine(Log.Dir, "instances");

        public string PipeName { get; private set; }
        private Thread _thread;
        private RpcHandler _handler;
        private ExternalEvent _event;
        private volatile bool _running;
        private NamedPipeServerStream _waiting;
        private readonly object _gate = new object();

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        /// <summary>Con un dialogo modal abierto Revit deshabilita su ventana principal.</summary>
        private static bool IsMainWindowDisabled()
        {
            try
            {
                using (var p = Process.GetCurrentProcess())
                {
                    var h = p.MainWindowHandle;
                    return h != IntPtr.Zero && !IsWindowEnabled(h);
                }
            }
            catch { return false; }
        }

        public void Start()
        {
            _handler = new RpcHandler();
            _event = ExternalEvent.Create(_handler);
            var nonce = new byte[16];
            RandomNumberGenerator.Fill(nonce);
            PipeName = "revit-mcp-" + Process.GetCurrentProcess().Id + "-" + Convert.ToHexString(nonce).ToLowerInvariant();
            _running = true;
            lock (_gate) { _waiting = CreatePipe(); }       // falla rapido si el pipe no se puede crear
            WriteInstanceFile();
            _thread = new Thread(Loop) { IsBackground = true, Name = "RevitMcp.Pipe" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            try   // despierta el WaitForConnection pendiente
            {
                using (var c = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut)) c.Connect(300);
            }
            catch { }
            lock (_gate) { try { _waiting?.Dispose(); } catch { } }
            try { File.Delete(InstanceFile()); } catch { }
        }

        private NamedPipeServerStream CreatePipe()
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new PipeAccessRule(
                WindowsIdentity.GetCurrent().User,
                PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Deny));                    // sin conexiones remotas
            return NamedPipeServerStreamAcl.Create(
                PipeName, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, security);
        }

        private static string InstanceFile()
        {
            return Path.Combine(InstancesDir, Process.GetCurrentProcess().Id + ".json");
        }

        private void WriteInstanceFile()
        {
            try
            {
                Directory.CreateDirectory(InstancesDir);
                var info = new Dictionary<string, object>
                {
                    ["pid"] = Process.GetCurrentProcess().Id,
                    ["pipe"] = PipeName,
                    ["started"] = DateTime.UtcNow.ToString("o"),
                };
                File.WriteAllText(InstanceFile(), JsonSerializer.Serialize(info));
            }
            catch (Exception ex) { Log.Write("No se pudo escribir el archivo de instancia: " + ex.Message); }
        }

        private void Loop()
        {
            while (_running)
            {
                NamedPipeServerStream pipe;
                lock (_gate) { pipe = _waiting; }
                try { pipe.WaitForConnection(); }
                catch (Exception ex)
                {
                    try { pipe.Dispose(); } catch { }
                    if (!_running) break;
                    Log.Write("Pipe: error esperando conexion: " + ex.Message);
                    Thread.Sleep(500);
                    try { lock (_gate) { _waiting = CreatePipe(); } } catch (Exception ex2) { Log.Write("Pipe: " + ex2.Message); Thread.Sleep(1000); }
                    continue;
                }
                if (!_running) { try { pipe.Dispose(); } catch { } break; }

                var connected = pipe;
                ThreadPool.QueueUserWorkItem(_ => Serve(connected));

                // Siempre debe haber una instancia libre esperando; si estan las 4 ocupadas se reintenta.
                NamedPipeServerStream next = null;
                for (int i = 0; i < 300 && _running && next == null; i++)
                {
                    try { next = CreatePipe(); }
                    catch (IOException) { Thread.Sleep(100); }
                }
                if (next == null) break;
                lock (_gate) { _waiting = next; }
            }
        }

        private void Serve(NamedPipeServerStream pipe)
        {
            try
            {
                using (pipe)
                {
                    string line;
                    try { line = ReadLine(pipe); }
                    catch (TimeoutException) { Reply(pipe, Fail(408, "Tiempo agotado esperando la peticion.")); return; }
                    catch (InvalidDataException ex) { Reply(pipe, Fail(413, ex.Message)); return; }
                    if (line == null) return;
                    Reply(pipe, HandleRequest(line));
                }
            }
            catch (Exception ex) { Log.Write("Serve: " + ex.GetType().Name + ": " + ex.Message); }
        }

        private static string ReadLine(NamedPipeServerStream pipe)
        {
            using (var cts = new CancellationTokenSource(IdleReadMs))
            {
                var ms = new MemoryStream();
                var buf = new byte[4096];
                while (true)
                {
                    int n;
                    try { n = pipe.ReadAsync(buf, 0, buf.Length, cts.Token).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { throw new TimeoutException(); }
                    if (n == 0) return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.ToArray());
                    int nl = Array.IndexOf(buf, (byte)'\n', 0, n);
                    if (nl >= 0) { ms.Write(buf, 0, nl); return Encoding.UTF8.GetString(ms.ToArray()); }
                    ms.Write(buf, 0, n);
                    if (ms.Length > MaxRequestBytes) throw new InvalidDataException("Peticion demasiado grande.");
                }
            }
        }

        private static void Reply(NamedPipeServerStream pipe, Dictionary<string, object> payload)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload);
            var bytes = new byte[json.Length + 1];
            Buffer.BlockCopy(json, 0, bytes, 0, json.Length);
            bytes[json.Length] = (byte)'\n';
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
            try { pipe.WaitForPipeDrain(); } catch { }      // el cliente debe leer todo antes de cerrar
        }

        private static Dictionary<string, object> Fail(int status, string message)
        {
            return new Dictionary<string, object> { ["ok"] = false, ["status"] = status, ["error"] = message };
        }

        private Dictionary<string, object> HandleRequest(string body)
        {
            string method;
            JsonElement p;
            try
            {
                using (var doc = JsonDocument.Parse(body))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object ||
                        !root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
                        return Fail(400, "Se esperaba {\"method\": \"...\", \"params\": {...}}.");
                    method = m.GetString();
                    p = root.TryGetProperty("params", out var pe) && pe.ValueKind == JsonValueKind.Object
                        ? pe.Clone()
                        : JsonDocument.Parse("{}").RootElement.Clone();
                }
            }
            catch (JsonException) { return Fail(400, "JSON invalido."); }

            if (method == "ping")   // no toca la API de Revit: responde aunque Revit este ocupado
                return new Dictionary<string, object> { ["ok"] = true, ["service"] = "revit-mcp", ["pid"] = Environment.ProcessId };

            var job = new Job { Method = method, Params = p };
            Log.Write("-> " + method);
            _handler.Queue.Enqueue(job);
            _event.Raise();

            int waitMs = SlowMethods.Contains(method) ? SlowWaitMs : WaitMs;
            var clock = Stopwatch.StartNew();
            while (!job.Done.Wait(BusyProbeMs))
            {
                // Si la peticion no arranco y la ventana principal esta deshabilitada, hay un dialogo modal
                // abierto: se responde al instante y la peticion se descarta (no se ejecutara al cerrarlo).
                if (!job.Started && IsMainWindowDisabled() && job.TryCancel())
                    return Fail(503, "revit_busy: Revit tiene un dialogo modal abierto (ventana principal deshabilitada). " +
                                     "Cierralo en Revit y reintenta. La peticion se descarto y no se ejecutara.");
                // Una peticion que no arranca no va a tardar menos por esperar mas: siempre el limite corto.
                if (clock.ElapsedMilliseconds < (job.Started ? waitMs : WaitMs)) continue;
                if (job.TryCancel())
                    return Fail(504, "Revit no atendio la peticion a tiempo (puede haber un comando en curso). Se descarto y no se ejecutara; termina el comando y reintenta.");
                if (job.Done.IsSet) break;
                return Fail(504, "'" + method + "' sigue ejecutandose en Revit despues de " + clock.ElapsedMilliseconds / 1000 + " s y puede terminar bien. " +
                                 "NO la repitas: espera y comprueba el resultado con una consulta (get_context, list_views...).");
            }

            var payload = job.Error != null
                ? Fail(job.Status, job.Error)
                : new Dictionary<string, object> { ["ok"] = true, ["result"] = job.Result };
            AddNotices(payload, job);
            return payload;
        }

        /// <summary>Avisos para Claude: dialogos descartados, guardas activadas y cambios reales en el modelo.</summary>
        private static void AddNotices(Dictionary<string, object> payload, Job job)
        {
            if (job.Dialogs.Count > 0) payload["dialogs_dismissed"] = job.Dialogs.ToList();
            if (job.Guards.Count > 0) payload["guards_triggered"] = job.Guards.ToList();
            if (job.Added.Count + job.Modified.Count + job.Deleted.Count > 0)
            {
                payload["change_set"] = new Dictionary<string, object>
                {
                    ["added"] = job.Added.Take(MaxIdsInChangeSet).ToList(),
                    ["modified"] = job.Modified.Take(MaxIdsInChangeSet).ToList(),
                    ["deleted"] = job.Deleted.Take(MaxIdsInChangeSet).ToList(),
                    ["counts"] = new Dictionary<string, object>
                    {
                        ["added"] = job.Added.Count,
                        ["modified"] = job.Modified.Count,
                        ["deleted"] = job.Deleted.Count,
                    },
                };
            }
        }
    }

    // ------------------------------------------------------------------ tools (hilo de Revit)
    internal static partial class Tools
    {
        private const int DefaultLimit = 100;
        private const int MaxLimit = 500;
        private const int MaxDelete = 50;
        private const double FtToM = 0.3048;
        [ThreadStatic] private static bool _inDryRun;

        public static object Dispatch(UIApplication app, string method, JsonElement p)
        {
            var uidoc = app.ActiveUIDocument;
            if (method == "get_context") return Context(app);
            if (method == "open_project") return OpenProject(app, p);
            if (method == "create_project") return CreateProject(app, p);
            if (method == "create_family") return CreateFamily(app, p);
            if (method == "create_electrical_family") return CreateElectricalFamily(app, p);
            if (method == "create_titleblock_family") return CreateTitleBlockFamily(app, p);
            if (method == "create_pipe_wye_family") return CreatePipeWyeFamily(app, p);
            if (method == "list_family_templates") return ListFamilyTemplates(app, p);
            if (method == "close_project") return CloseProject(app, p);
            if (uidoc == null) throw new RpcException(409, "No hay ningun proyecto abierto en Revit.");
            if (method == "undo_last_action") return UndoLastAction(app, uidoc);
            var doc = ResolveDocument(app, uidoc, p, method);
            if (method == "backup_project") return BackupProject(doc, p);
            if (method == "save_project") return SaveProject(doc);
            if (Array.IndexOf(WriteMethods, method) >= 0) RequireBackup(doc);
            if (!_inDryRun && p.ValueKind == JsonValueKind.Object && p.TryGetProperty("dry_run", out var dry) && dry.ValueKind == JsonValueKind.True)
            {
                if (Array.IndexOf(WriteMethods, method) < 0 || method == "batch_execute")
                    throw new RpcException(400, "dry_run solo aplica a herramientas de escritura individuales (no batch_execute).");
                _inDryRun = true;
                var mark = ChangeMark.Take();
                using (var tg = new TransactionGroup(doc, "Claude MCP: dry_run " + method))
                {
                    tg.Start();
                    try
                    {
                        var res = Dispatch(app, method, p);
                        tg.RollBack();
                        return new Dictionary<string, object> { ["dry_run"] = true, ["would_return"] = res, ["note"] = "SIMULACION: se ejecuto y se revirtio. El modelo no cambio; los ids de 'would_return' ya no existen." };
                    }
                    catch { try { tg.RollBack(); } catch { } throw; }
                    finally { _inDryRun = false; mark.Restore(); }
                }
            }

            switch (method)
            {
                case "batch_execute": return BatchExecute(app, p);
                case "set_elements_visibility": return SetElementsVisibility(doc, p);
                case "create_mesh_shape": return CreateMeshShape(doc, p);
                case "create_view_3d": return CreateView3D(doc, p);
                case "set_view_style": return SetViewStyle(doc, p);
                case "list_materials": return ListMaterials(doc, p);
                case "create_material": return CreateMaterial(doc, p);
                case "create_type_with_material": return CreateTypeWithMaterial(doc, p);
                case "create_layered_type": return CreateLayeredType(doc, p);
                case "list_fill_patterns": return ListFillPatterns(doc, p);
                case "setup_panel": return SetupPanel(doc, p);
                case "create_circuit": return CreateCircuit(doc, p);
                case "list_circuits": return ListCircuits(doc, p);
                case "create_panel_schedule": return CreatePanelSchedule(doc, p);
                case "create_drafting_view": return CreateDraftingView(doc, p);
                case "draw_detail_lines": return DrawDetailLines(doc, p);
                case "configure_view": return ConfigureView(doc, p);
                case "create_pipe_network": return CreatePipeNetwork(doc, p);
                case "configure_pipe_system": return ConfigurePipeSystem(doc, p);
                case "create_room_separation": return CreateRoomSeparation(doc, p);
                case "create_dimension_chain": return CreateDimensionChain(doc, p);
                case "create_spot_elevation": return CreateSpotElevation(doc, p);
                case "edit_floor_boundary": return EditFloorBoundary(doc, p);
                case "join_elements": return JoinElements(doc, p);
                case "replace_text": return ReplaceText(doc, p);
                case "set_level_extents": return SetLevelExtents(doc, p);
                case "extract_family": return ExtractFamily(doc, p);
                case "set_elements_graphics": return SetElementsGraphics(doc, p);
                case "create_text_note": return CreateTextNote(doc, p);
                case "export_document": return ExportDocument(doc, p);
                case "layout_sheet": return LayoutSheet(doc, p);
                case "move_elements": return MoveElements(doc, p);
                case "copy_elements": return CopyElements(doc, p);
                case "rotate_elements": return RotateElements(doc, p);
                case "create_column": return CreateColumn(doc, p);
                case "create_roof": return CreateRoof(doc, p);
                case "create_stairs": return CreateStairs(doc, p);
                case "import_cad": return ImportCad(doc, p);
                case "verify_elements": return VerifyElements(doc, p);
                case "add_family_extrusion": return AddFamilyExtrusion(doc, p);
                case "add_family_revolve": return AddFamilyRevolve(doc, p);
                case "add_family_box": return AddFamilyBox(doc, p);
                case "create_curtain_wall": return CreateCurtainWall(doc, p);
                case "create_stairs_path": return CreateStairsPath(doc, p);
                case "modify_wall": return ModifyWall(doc, p);
                case "change_element_type": return ChangeElementType(doc, p);
                case "mirror_elements": return MirrorElementsTool(doc, p);
                case "create_ceiling": return CreateCeiling(doc, p);
                case "create_wall_opening": return CreateWallOpening(doc, p);
                case "create_floor_opening": return CreateFloorOpening(doc, p);
                case "create_railing": return CreateRailing(doc, p);
                case "create_stairs_railing": return CreateStairsRailing(doc, p);
                case "flip_element": return FlipElement(doc, p);
                case "add_family_block": return AddFamilyBlock(doc, p);
                case "add_family_sweep": return AddFamilySweep(doc, p);
                case "add_family_blend": return AddFamilyBlend(doc, p);
                case "set_family_formula": return SetFamilyFormula(doc, p);
                case "set_family_type": return SetFamilyType(doc, p);
                case "add_family_parameter": return AddFamilyParameter(doc, p);
                case "add_family_type": return AddFamilyType(doc, p);
                case "get_family_info": return GetFamilyInfo(doc);
                case "save_family": return SaveFamily(app, doc, p);
                case "snapshot_model": return SnapshotModel(doc, p);
                case "compare_snapshots": return CompareSnapshots(doc, p);
                case "route_pipe": return RoutePipe(doc, p);
                case "connect_branch": return ConnectBranch(doc, p);
                case "create_grid": return CreateGrid(doc, p);
                case "add_project_parameter": return AddProjectParameter(doc, p);
                case "list_links": return ListLinks(doc);
                case "link_revit_file": return LinkRevitFile(doc, p);
                case "duplicate_view": return DuplicateView(doc, p);
                case "list_view_templates": return ListViewTemplates(doc, p);
                case "apply_view_template": return ApplyViewTemplate(doc, p);
                case "list_schedule_fields": return ListScheduleFields(doc, p);
                case "create_schedule": return CreateSchedule(doc, p);
                case "get_schedule_data": return GetScheduleData(doc, p);
                case "create_elevation": return CreateElevation(doc, p);
                case "create_dimension": return CreateDimension(doc, p);
                case "list_types": return ListTypes(doc, p);
                case "place_view_on_sheet": return PlaceViewOnSheet(doc, p);
                case "create_section": return CreateSection(doc, p);
                case "tag_elements": return TagElements(doc, p);
                case "measure_distance": return MeasureDistance(doc, p);
                case "export_quantities_csv": return ExportQuantitiesCsv(doc, p);
                case "list_pipe_types": return ListPipeTypes(doc);
                case "list_connectors": return ListConnectors(doc, p);
                case "create_pipe": return CreatePipe(doc, p);
                case "connect_pipes": return ConnectPipes(doc, p);
                case "get_quantities": return GetQuantities(doc, p);
                case "create_wall_loop": return CreateWallLoop(doc, p);
                case "list_families": return ListFamilies(doc, p);
                case "load_family": return LoadFamilyFile(doc, p);
                case "place_family_instance": return PlaceFamilyInstance(doc, p);
                case "get_warnings": return GetWarnings(doc, p);
                case "check_clashes": return CheckClashes(doc, p);
                case "inspect_element": return InspectElement(doc, p);
                case "review_model": return ReviewModel(doc);
                case "compare_expected": return CompareExpected(doc, p);
                case "export_view_image": return ExportViewImage(doc, p);
                case "list_floor_types": return ListFloorTypes(doc);
                case "create_floor": return CreateFloor(doc, p);
                case "create_room": return CreateRoom(doc, p);
                case "list_wall_types": return ListWallTypes(doc);
                case "create_level": return CreateLevel(doc, p);
                case "create_wall": return CreateWall(doc, p);
                case "create_sheet": return CreateSheet(doc, p);
                case "get_project_info": return ProjectInfo(app, doc);
                case "list_levels": return ListLevels(doc);
                case "list_views": return ListViews(doc, p);
                case "list_sheets": return ListSheets(doc, p);
                case "get_selection": return GetSelection(uidoc, doc);
                case "get_elements_by_category": return ElementsByCategory(doc, p);
                case "get_element_parameters": return ElementParameters(doc, p);
                case "set_parameter": return SetParameter(doc, p);
                case "select_elements": return SelectElements(uidoc, doc, p);
                case "delete_elements": return DeleteElements(doc, p);
                default: throw new RpcException(404, "Metodo desconocido: " + method);
            }
        }

        // ---- ciclo de vida de proyectos
        public static bool IsLifecycle(string method)
        {
            return method == "open_project" || method == "create_project" || method == "close_project" || method == "create_family" || method == "create_electrical_family" || method == "create_titleblock_family" || method == "create_pipe_wye_family" || method == "save_family" || method == "extract_family" || method == "save_project";
        }

        private static string RequirePath(JsonElement p, string key, string extension)
        {
            var raw = GetString(p, key).Trim();
            string full;
            try { full = Path.GetFullPath(raw); }
            catch (Exception) { throw new RpcException(400, "'" + key + "' no es una ruta valida."); }
            if (!Path.IsPathRooted(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal))
                throw new RpcException(400, "'" + key + "' debe ser una ruta absoluta local (ej. C:\\Proyectos\\casa" + extension + ").");
            if (!string.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase))
                throw new RpcException(400, "'" + key + "' debe terminar en " + extension + ".");
            return full;
        }

        private static string info_title(Document d)
        {
            try { return d.Title; } catch { return "?"; }
        }

        private static object DocInfo(Document d)
        {
            return new Dictionary<string, object> { ["title"] = d.Title, ["path"] = d.PathName };
        }

        private static object OpenProject(UIApplication app, JsonElement p)
        {
            // Acepta proyectos (.rvt) y familias (.rfa): sin esto no habia forma de volver a editar una familia ya guardada.
            var raw = GetString(p, "path").Trim();
            bool isFamily = string.Equals(Path.GetExtension(raw), ".rfa", StringComparison.OrdinalIgnoreCase);
            var path = RequirePath(p, "path", isFamily ? ".rfa" : ".rvt");
            if (!File.Exists(path)) throw new RpcException(400, "No existe el archivo: " + path);
            var uidoc = app.OpenAndActivateDocument(path);
            return DocInfo(uidoc.Document);
        }

        private static object CreateProject(UIApplication app, JsonElement p)
        {
            var path = RequirePath(p, "path", ".rvt");
            if (File.Exists(path)) throw new RpcException(400, "Ya existe un archivo en esa ruta; no se sobrescribe: " + path);
            var dir = Path.GetDirectoryName(path);
            if (!Directory.Exists(dir)) throw new RpcException(400, "No existe la carpeta: " + dir);
            string template = p.TryGetProperty("template", out var t) && t.ValueKind == JsonValueKind.String
                ? RequirePath(p, "template", ".rte")
                : app.Application.DefaultProjectTemplate;
            if (string.IsNullOrEmpty(template) || !File.Exists(template))
                throw new RpcException(400, "No hay plantilla por defecto; pasa 'template' (ruta a un .rte).");

            var doc = app.Application.NewProjectDocument(template);
            try { doc.SaveAs(path); }
            finally { try { doc.Close(false); } catch { } }
            var uidoc = app.OpenAndActivateDocument(path);
            lock (BackedUp) BackedUp.Add(Path.GetFullPath(path));    // proyecto nuevo creado aqui: no hay trabajo previo que proteger
            return DocInfo(uidoc.Document);
        }

        // Guarda sin cerrar. Antes no habia forma: el boton Guardar de Revit solo se habilita con la ventana
        // al frente, asi que el agente tenia que tomar el control de la pantalla para pulsar Ctrl+S.
        private static object SaveProject(Document doc)
        {
            if (string.IsNullOrEmpty(doc.PathName))
                throw new RpcException(400, "'" + doc.Title + "' nunca se guardo (no tiene ruta). Para un proyecto nuevo usa create_project; para una familia, save_family.");
            if (doc.IsReadOnly) throw new RpcException(400, "'" + doc.Title + "' esta abierto como solo lectura; no se puede guardar.");
            if (doc.IsWorkshared)
                throw new RpcException(400, "'" + doc.Title + "' es un modelo compartido: sincroniza con el archivo central desde Revit (no se guarda desde el MCP).");
            if (doc.IsModifiable)
                throw new RpcException(409, "Hay una transaccion abierta; termina la operacion en curso antes de guardar.");
            RequireBackup(doc);       // sobrescribe el archivo: exige la copia previa como cualquier escritura
            bool wasModified = doc.IsModified;
            doc.Save();
            long size = 0;
            try { size = new FileInfo(doc.PathName).Length; } catch { }
            return new Dictionary<string, object>
            {
                ["saved"] = true,
                ["title"] = doc.Title,
                ["path"] = doc.PathName,
                ["had_changes"] = wasModified,
                ["size_mb"] = Math.Round(size / 1048576.0, 1),
            };
        }

        private static object CloseProject(UIApplication app, JsonElement p)
        {
            if (!p.TryGetProperty("confirm", out var c) || c.ValueKind != JsonValueKind.True)
                throw new RpcException(400, "close_project requiere confirm=true.");
            if (!p.TryGetProperty("save", out var s) || (s.ValueKind != JsonValueKind.True && s.ValueKind != JsonValueKind.False))
                throw new RpcException(400, "close_project requiere 'save' (true/false): true guarda antes de cerrar, false DESCARTA los cambios.");
            bool save = s.ValueKind == JsonValueKind.True;
            var uidoc = app.ActiveUIDocument;
            if (uidoc == null) throw new RpcException(409, "No hay ningun proyecto abierto en Revit.");
            var doc = ResolveDocument(app, uidoc, p, "close_project");
            if (save && string.IsNullOrEmpty(doc.PathName))
                throw new RpcException(400, "El proyecto '" + doc.Title + "' nunca se guardo (no tiene ruta); no se puede guardar al cerrar. Usa save=false para descartarlo.");
            var info = DocInfo(doc);
            if (doc.Equals(uidoc.Document))
            {
                // Si hay otro documento abierto con archivo, se activa ese y el que se cierra deja de ser el activo:
                // asi se cierra directo con la API, sin el comando "Cerrar" ni su dialogo "¿Guardar cambios?" (que en
                // familias no siempre llega como TaskDialog y se quedaba abierto bloqueando el puente).
                var other = app.Application.Documents.Cast<Document>()
                    .FirstOrDefault(d => !d.Equals(doc) && !d.IsLinked && !string.IsNullOrEmpty(d.PathName));
                if (other != null)
                {
                    try
                    {
                        if (save) doc.Save();
                        app.OpenAndActivateDocument(other.PathName);
                        doc.Close(false);
                        return new Dictionary<string, object> { ["closed"] = info, ["saved"] = save, ["now_active"] = other.Title };
                    }
                    catch (Exception ex) { Log.Write("close_project via activar otro: " + ex.Message); }
                }
                // La API no deja cerrar el documento activo: se lanza el comando "Cerrar" de Revit, que corre
                // cuando termina esta tool. Con save=false se responde "No" al aviso de guardado.
                if (save) doc.Save();
                else Interlocked.Exchange(ref App.DiscardUntilTicks, DateTime.UtcNow.AddSeconds(20).Ticks);
                app.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.Close));
                return new Dictionary<string, object> { ["closing"] = info, ["saved"] = save,
                    ["note"] = "El cierre del documento activo se ejecuta justo despues; confirma con get_context." };
            }
            doc.Close(save);
            return new Dictionary<string, object> { ["closed"] = info, ["saved"] = save };
        }

        // ---- contexto / seleccion de documento
        private static object Context(UIApplication app)
        {
            var active = app.ActiveUIDocument?.Document;
            var docs = new List<object>();
            foreach (Document d in app.Application.Documents)
            {
                if (d.IsLinked) continue;
                docs.Add(new Dictionary<string, object>
                {
                    ["title"] = d.Title,
                    ["path"] = d.PathName,
                    ["is_active"] = active != null && d.Equals(active),
                    ["is_family"] = d.IsFamilyDocument,
                    ["is_workshared"] = d.IsWorkshared,
                });
            }
            return new Dictionary<string, object>
            {
                ["revit_version"] = app.Application.VersionNumber,
                ["documents"] = docs,
                ["note"] = "Pasa 'document' (titulo o ruta exacta) en una tool para actuar sobre un documento abierto que no sea el activo. Seleccion y get_selection solo funcionan en el activo.",
            };
        }

        private static Document ResolveDocument(UIApplication app, UIDocument uidoc, JsonElement p, string method)
        {
            if (!p.TryGetProperty("document", out var v) || v.ValueKind == JsonValueKind.Null) return uidoc.Document;
            if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                throw new RpcException(400, "'document' debe ser un texto (titulo o ruta).");
            var key = v.GetString().Trim();
            var matches = new List<Document>();
            foreach (Document d in app.Application.Documents)
            {
                if (d.IsLinked) continue;
                if (string.Equals(d.Title, key, StringComparison.OrdinalIgnoreCase) ||
                    (d.PathName.Length > 0 && string.Equals(d.PathName, key, StringComparison.OrdinalIgnoreCase)))
                    matches.Add(d);
            }
            if (matches.Count == 0)
                throw new RpcException(400, "No hay un documento abierto '" + key + "'. Usa get_context para ver los abiertos.");
            if (matches.Count > 1)
                throw new RpcException(400, "'" + key + "' coincide con varios documentos; usa la ruta completa.");
            if (!matches[0].Equals(uidoc.Document) && (method == "get_selection" || method == "select_elements"))
                throw new RpcException(409, method + " solo funciona en el documento activo.");
            return matches[0];
        }

        // ---- lectura
        private static object ProjectInfo(UIApplication app, Document doc)
        {
            var view = doc.ActiveView;
            return new Dictionary<string, object>
            {
                ["title"] = doc.Title,
                ["path"] = doc.PathName,
                ["is_workshared"] = doc.IsWorkshared,
                ["revit_version"] = app.Application.VersionNumber,
                ["revit_build"] = app.Application.VersionBuild,
                ["active_view"] = view == null ? null : new Dictionary<string, object>
                    { ["id"] = view.Id.Value, ["name"] = view.Name },
                ["internal_units"] = "feet",
            };
        }

        private static object ListLevels(Document doc)
        {
            using (var col = new FilteredElementCollector(doc).OfClass(typeof(Level)))
            {
                return col.Cast<Level>().OrderBy(l => l.Elevation).Select(l => new Dictionary<string, object>
                {
                    ["id"] = l.Id.Value,
                    ["name"] = l.Name,
                    ["elevation_ft"] = Math.Round(l.Elevation, 4),
                    ["elevation_m"] = Math.Round(l.Elevation * FtToM, 4),
                }).ToList();
            }
        }

        private static object ListViews(Document doc, JsonElement p)
        {
            using (var col = new FilteredElementCollector(doc).OfClass(typeof(View)))
            {
                return col.Cast<View>().Where(v => !v.IsTemplate).Take(Limit(p)).Select(v =>
                    new Dictionary<string, object>
                    {
                        ["id"] = v.Id.Value,
                        ["name"] = v.Name,
                        ["type"] = v.ViewType.ToString(),
                    }).ToList();
            }
        }

        private static object ListSheets(Document doc, JsonElement p)
        {
            using (var col = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)))
            {
                return col.Cast<ViewSheet>().Take(Limit(p)).Select(s => new Dictionary<string, object>
                {
                    ["id"] = s.Id.Value,
                    ["number"] = s.SheetNumber,
                    ["name"] = s.Name,
                }).ToList();
            }
        }

        private static object GetSelection(UIDocument uidoc, Document doc)
        {
            var list = new List<object>();
            foreach (var id in uidoc.Selection.GetElementIds())
            {
                var el = doc.GetElement(id);
                if (el != null) list.Add(Summary(el));
            }
            return list;
        }

        private static object ElementsByCategory(Document doc, JsonElement p)
        {
            var bic = ResolveCategory(GetString(p, "category"));
            int limit = Limit(p), total = 0;
            var items = new List<object>();
            using (var col = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
            {
                foreach (var el in col)
                {
                    total++;
                    if (items.Count < limit) items.Add(Summary(el));
                }
            }
            return new Dictionary<string, object>
                { ["total"] = total, ["returned"] = items.Count, ["elements"] = items };
        }

        private static object ElementParameters(Document doc, JsonElement p)
        {
            var el = GetElement(doc, GetLong(p, "element_id"));
            var list = new List<Dictionary<string, object>>();
            foreach (Parameter prm in el.Parameters)
            {
                try
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["name"] = prm.Definition.Name,
                        ["type"] = prm.StorageType.ToString(),
                        ["value"] = ParamValue(prm),
                        ["read_only"] = prm.IsReadOnly,
                    });
                }
                catch { /* parametros especiales que no se pueden leer */ }
            }
            list.Sort((a, b) => string.Compare((string)a["name"], (string)b["name"], StringComparison.OrdinalIgnoreCase));
            return new Dictionary<string, object> { ["element"] = Summary(el), ["parameters"] = list };
        }

        // ---- escritura (todas en Transaction: se deshacen con Ctrl+Z)
        private static object SetParameter(Document doc, JsonElement p)
        {
            var el = GetElement(doc, GetLong(p, "element_id"));
            var name = GetString(p, "name");
            if (!p.TryGetProperty("value", out var value)) throw new RpcException(400, "Falta 'value'.");
            var prm = el.LookupParameter(name);
            if (prm == null) throw new RpcException(400, "El elemento no tiene el parametro '" + name + "'.");
            if (prm.IsReadOnly) throw new RpcException(400, "El parametro '" + name + "' es de solo lectura.");

            return InTransaction(doc, "Claude MCP: set_parameter", () =>
            {
                bool ok;
                switch (prm.StorageType)
                {
                    case StorageType.String:
                        ok = prm.Set(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
                        break;
                    case StorageType.Integer:
                        if (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
                            ok = prm.Set(value.GetBoolean() ? 1 : 0);
                        else if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
                            ok = prm.Set(i);
                        else
                            ok = prm.SetValueString(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
                        break;
                    case StorageType.Double:
                        // Texto: SetValueString lo interpreta en las unidades del proyecto. Numero: se convierte aqui desde esas
                        // mismas unidades. Antes un numero pasaba por texto (falla si el proyecto usa coma decimal) y, si fallaba,
                        // se guardaba tal cual en PIES sin avisar.
                        if (value.ValueKind == JsonValueKind.Number)
                        {
                            double num = value.GetDouble();
                            ForgeTypeId unit = null;
                            try { unit = prm.GetUnitTypeId(); } catch (Autodesk.Revit.Exceptions.InvalidOperationException) { }   // sin unidad
                            ok = prm.Set(unit != null && UnitUtils.IsUnit(unit) ? UnitUtils.ConvertToInternalUnits(num, unit) : num);
                        }
                        else ok = prm.SetValueString(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText());
                        break;
                    case StorageType.ElementId:
                        // Material, nivel, tipo...: se acepta un id numerico o, para materiales, el NOMBRE del material
                        // (lo habitual en familias y elementos). Antes devolvia "Tipo de parametro no soportado".
                        {
                            ElementId target = null;
                            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var idNum)) target = new ElementId(idNum);
                            else if (value.ValueKind == JsonValueKind.String)
                            {
                                string sv = value.GetString().Trim();
                                if (long.TryParse(sv, out var idTxt)) target = new ElementId(idTxt);
                                else if (sv.Length == 0 || string.Equals(sv, "<None>", StringComparison.OrdinalIgnoreCase) || string.Equals(sv, "ninguno", StringComparison.OrdinalIgnoreCase)) target = ElementId.InvalidElementId;
                                else
                                {
                                    var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                                        .FirstOrDefault(m => string.Equals(m.Name, sv, StringComparison.OrdinalIgnoreCase));
                                    if (mat == null) throw new RpcException(400, "'" + name + "' guarda un elemento: pasa su id numerico o el nombre exacto de un material del documento (no existe el material '" + sv + "'; ver list_materials).");
                                    target = mat.Id;
                                }
                            }
                            else throw new RpcException(400, "'" + name + "' guarda un elemento: pasa su id numerico o el nombre de un material.");
                            if (target != ElementId.InvalidElementId && doc.GetElement(target) == null) throw new RpcException(400, "No existe el elemento " + target.Value + ".");
                            ok = prm.Set(target);
                        }
                        break;
                    default:
                        throw new RpcException(400, "Tipo de parametro no soportado: " + prm.StorageType);
                }
                if (!ok) throw new RpcException(400, "Revit rechazo el valor para '" + name + "'.");
                return new Dictionary<string, object>
                    { ["element_id"] = el.Id.Value, ["name"] = name, ["new_value"] = ParamValue(prm) };
            });
        }

        private static object SelectElements(UIDocument uidoc, Document doc, JsonElement p)
        {
            var ids = new List<ElementId>();
            var missing = new List<long>();
            foreach (var raw in GetIds(p, "element_ids", MaxLimit))
            {
                if (doc.GetElement(new ElementId(raw)) != null) ids.Add(new ElementId(raw));
                else missing.Add(raw);
            }
            uidoc.Selection.SetElementIds(ids);
            return new Dictionary<string, object> { ["selected"] = ids.Count, ["missing_ids"] = missing };
        }

        private static object DeleteElements(Document doc, JsonElement p)
        {
            if (!p.TryGetProperty("confirm", out var c) || c.ValueKind != JsonValueKind.True)
                throw new RpcException(400, "delete_elements requiere confirm=true.");
            var ids = new List<ElementId>();
            foreach (var raw in GetIds(p, "element_ids", MaxDelete))
                if (doc.GetElement(new ElementId(raw)) != null) ids.Add(new ElementId(raw));
            if (ids.Count == 0) throw new RpcException(400, "Ninguno de los ids existe.");

            return InTransaction(doc, "Claude MCP: delete_elements", () =>
            {
                var deleted = doc.Delete(ids);   // puede borrar tambien elementos dependientes
                return new Dictionary<string, object>
                    { ["requested"] = ids.Count, ["deleted_total"] = deleted.Count };
            });
        }

        // ---- creacion (medidas en METROS; Revit las guarda en pies)
        private static object ListWallTypes(Document doc)
        {
            using (var col = new FilteredElementCollector(doc).OfClass(typeof(WallType)))
            {
                return col.Cast<WallType>().Select(t => new Dictionary<string, object>
                {
                    ["id"] = t.Id.Value,
                    ["name"] = t.Name,
                    ["kind"] = t.Kind.ToString(),
                    ["width_m"] = Math.Round(t.Width * FtToM, 4),
                }).OrderBy(d => (string)d["name"]).ToList();
            }
        }

        private static double GetNumber(JsonElement p, string key)
        {
            if (!p.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number)
                throw new RpcException(400, "Falta o es invalido '" + key + "' (numero).");
            var d = v.GetDouble();
            if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 10000)
                throw new RpcException(400, "'" + key + "' fuera de rango (|valor| <= 10000 m).");
            return d;
        }

        private static XYZ GetPoint(JsonElement p, string key, double z)
        {
            if (!p.TryGetProperty(key, out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() != 2)
                throw new RpcException(400, "'" + key + "' debe ser [x, y] en metros.");
            var xs = a.EnumerateArray().ToList();
            foreach (var e in xs)
                if (e.ValueKind != JsonValueKind.Number) throw new RpcException(400, "'" + key + "' debe contener numeros.");
            double x = xs[0].GetDouble(), y = xs[1].GetDouble();
            if (Math.Abs(x) > 10000 || Math.Abs(y) > 10000) throw new RpcException(400, "'" + key + "' fuera de rango.");
            return new XYZ(x / FtToM, y / FtToM, z);
        }

        private static object CreateLevel(Document doc, JsonElement p)
        {
            double elevM = GetNumber(p, "elevation_m");
            string name = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (name != null && new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                    .Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe un nivel llamado '" + name + "'.");
            return InTransaction(doc, "Claude MCP: create_level", () =>
            {
                var level = Level.Create(doc, elevM / FtToM);
                if (!string.IsNullOrWhiteSpace(name)) level.Name = name;
                return new Dictionary<string, object>
                    { ["id"] = level.Id.Value, ["name"] = level.Name, ["elevation_m"] = Math.Round(level.Elevation * FtToM, 4) };
            });
        }

        private static object CreateWall(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            var a = GetPoint(p, "start", level.Elevation);
            var b = GetPoint(p, "end", level.Elevation);
            if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance)
                throw new RpcException(400, "El muro es demasiado corto (inicio y fin coinciden).");
            Curve wallCurve = Line.CreateBound(a, b);
            if (p.TryGetProperty("mid", out var midv) && midv.ValueKind != JsonValueKind.Null)
            {
                var m = GetPoint(p, "mid", level.Elevation);
                var ab = (b - a); var am = (m - a);
                if (ab.CrossProduct(am).GetLength() < 1e-4 * ab.GetLength() || m.DistanceTo(a) < 0.01 || m.DistanceTo(b) < 0.01)
                    throw new RpcException(400, "'mid' no puede estar alineado con inicio y fin (seria una recta): indica un punto intermedio fuera de la linea.");
                wallCurve = Arc.Create(a, b, m);
            }
            double heightFt = 3.0 / FtToM;   // 3 m, igual que create_wall_loop (con wall_type eran 3 PIES = 0.91 m)
            if (p.TryGetProperty("height_m", out var h) && h.ValueKind == JsonValueKind.Number)
            {
                var hm = h.GetDouble();
                if (hm <= 0 || hm > 1000) throw new RpcException(400, "height_m debe estar entre 0 y 1000 m.");
                heightFt = hm / FtToM;
            }
            WallType type = null;
            if (p.TryGetProperty("wall_type", out var wt) && wt.ValueKind == JsonValueKind.String)
            {
                var wanted = wt.GetString();
                type = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                    .FirstOrDefault(t => string.Equals(t.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (type == null) throw new RpcException(400, "No existe el tipo de muro '" + wanted + "'. Usa list_wall_types.");
            }
            return InTransaction(doc, "Claude MCP: create_wall", () =>
            {
                var wall = type != null
                    ? Wall.Create(doc, wallCurve, type.Id, level.Id, heightFt, 0, false, false)
                    : Wall.Create(doc, wallCurve, level.Id, false);
                if (type == null)
                    wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.Set(heightFt);
                return new Dictionary<string, object>
                {
                    ["id"] = wall.Id.Value,
                    ["type"] = wall.WallType.Name,
                    ["length_m"] = Math.Round(wall.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH).AsDouble() * FtToM, 4),
                    ["height_m"] = Math.Round((wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0) * FtToM, 3),
                };
            });
        }

        private static bool PointInPolygon(XYZ q, List<XYZ> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                if ((poly[i].Y > q.Y) != (poly[j].Y > q.Y) && q.X < (poly[j].X - poly[i].X) * (q.Y - poly[i].Y) / (poly[j].Y - poly[i].Y) + poly[i].X) inside = !inside;
            return inside;
        }

        private const double SqFtToSqM = 0.09290304;
        private const int MaxBoundaryPoints = 200;

        private static readonly string[] BatchTools =
            { "create_level", "create_wall", "create_floor", "create_room", "create_sheet", "set_parameter", "delete_elements", "load_family", "place_family_instance", "create_pipe", "create_wall_loop", "place_view_on_sheet", "create_section", "create_schedule", "create_elevation", "create_dimension", "route_pipe", "connect_branch", "create_grid", "duplicate_view", "create_material", "create_type_with_material", "create_layered_type", "create_text_note", "layout_sheet", "move_elements", "copy_elements", "rotate_elements", "create_column", "create_roof",
              "setup_panel", "create_circuit", "create_panel_schedule", "create_drafting_view", "draw_detail_lines", "configure_view", "create_pipe_network", "configure_pipe_system", "set_elements_graphics",
              "create_room_separation", "create_dimension_chain", "create_spot_elevation", "join_elements", "replace_text", "tag_elements", "set_level_extents",
              // alineado con BATCH_TOOLS del servidor Python (antes las aceptaba Python y las rechazaba Revit)
              "create_view_3d", "create_mesh_shape", "set_elements_visibility",
              // familias: modelar decenas de piezas en una sola llamada y un solo Ctrl+Z
              "add_family_block", "add_family_box", "add_family_extrusion", "add_family_revolve", "add_family_sweep", "add_family_blend",
              "add_family_parameter", "set_family_formula", "add_family_type", "set_family_type" };
        private static readonly Regex RefRe = new Regex(@"^\$(\d{1,2})\.([A-Za-z_][A-Za-z0-9_]*)$");

        /// <summary>Sustituye textos "$N.campo" por el valor del resultado de la operacion N.</summary>
        private static JsonNode ResolveRefs(JsonNode node, List<Dictionary<string, object>> results, int index)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var str))
            {
                var m = RefRe.Match(str);
                if (!m.Success) return node;
                int n = int.Parse(m.Groups[1].Value);
                if (n >= index || n >= results.Count)
                    throw new RpcException(400, "La referencia " + str + " debe apuntar a una operacion anterior.");
                if (!results[n].TryGetValue(m.Groups[2].Value, out var val) || val == null)
                    throw new RpcException(400, "La operacion " + n + " no devolvio el campo '" + m.Groups[2].Value + "' (" + str + ").");
                return JsonSerializer.SerializeToNode(val);
            }
            if (node is JsonObject o)
            {
                foreach (var key in o.Select(kv => kv.Key).ToList())
                {
                    var child = o[key];
                    var res = ResolveRefs(child, results, index);
                    if (!ReferenceEquals(res, child)) o[key] = res;
                }
            }
            else if (node is JsonArray a)
            {
                for (int i = 0; i < a.Count; i++)
                {
                    var child = a[i];
                    var res = ResolveRefs(child, results, index);
                    if (!ReferenceEquals(res, child)) a[i] = res;
                }
            }
            return node;
        }

        private static object BatchExecute(UIApplication app, JsonElement p)
        {
            if (!p.TryGetProperty("operations", out var ops) || ops.ValueKind != JsonValueKind.Array)
                throw new RpcException(400, "Falta 'operations' (lista de {tool, arguments}).");
            int count = ops.GetArrayLength();
            if (count < 1 || count > 50) throw new RpcException(400, "'operations' admite de 1 a 50 operaciones.");
            // Mismo documento para todas: el 'document' de la llamada (o el activo).
            string docKey = p.TryGetProperty("document", out var dk) && dk.ValueKind == JsonValueKind.String ? dk.GetString() : null;
            var doc = ResolveDocument(app, app.ActiveUIDocument, p, "batch_execute");

            var results = new List<Dictionary<string, object>>();
            var mark = ChangeMark.Take();
            using (var group = new TransactionGroup(doc, "Claude MCP: batch_execute (" + count + ")"))
            {
                group.Start();
                int i = 0;
                try
                {
                    foreach (var op in ops.EnumerateArray())
                    {
                        string tool = op.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                        if (tool == null || Array.IndexOf(BatchTools, tool) < 0)
                            throw new RpcException(400, "tool no admitida en batch: " + tool);
                        JsonNode args = op.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                            ? JsonNode.Parse(a.GetRawText()) : new JsonObject();
                        args = ResolveRefs(args, results, i);
                        if (docKey != null) ((JsonObject)args)["document"] = docKey;
                        using (var jd = JsonDocument.Parse(args.ToJsonString()))
                        {
                            var r = Dispatch(app, tool, jd.RootElement.Clone());
                            var dict = r as Dictionary<string, object> ?? new Dictionary<string, object> { ["result"] = r };
                            results.Add(dict);
                        }
                        i++;
                    }
                    group.Assimilate();   // un solo paso en el historial de deshacer
                }
                catch (Exception ex)
                {
                    if (group.GetStatus() == TransactionStatus.Started) group.RollBack();
                    mark.Restore();       // lo revertido no cuenta como cambio
                    string msg = ex is RpcException ? ex.Message : ex.GetType().Name + ": " + ex.Message;
                    throw new RpcException(400, "Fallo la operacion " + i + " del batch; se revirtio TODO (no se hizo ningun cambio). " + msg);
                }
            }
            return new Dictionary<string, object> { ["count"] = count, ["results"] = results };
        }

        // ---- proteccion: copia previa y deshacer seguro
        private static readonly string[] WriteMethods =
            { "create_room_separation", "create_dimension_chain", "create_spot_elevation", "join_elements", "replace_text", "edit_floor_boundary", "set_level_extents", "setup_panel", "create_circuit", "create_panel_schedule", "create_drafting_view", "draw_detail_lines", "configure_view", "create_pipe_network", "configure_pipe_system", "set_elements_graphics", "create_curtain_wall", "create_stairs_path", "modify_wall", "change_element_type", "mirror_elements", "create_ceiling", "create_wall_opening", "create_floor_opening", "create_railing", "create_stairs_railing", "flip_element", "add_family_block", "add_family_sweep", "add_family_blend", "set_family_formula", "set_family_type", "add_family_extrusion", "add_family_revolve", "add_family_box", "add_family_parameter", "add_family_type", "save_family", "create_stairs", "import_cad", "create_level", "create_wall", "create_floor", "create_room", "create_sheet", "set_parameter", "delete_elements", "batch_execute", "load_family", "place_family_instance", "create_pipe", "connect_pipes", "create_wall_loop", "place_view_on_sheet", "create_section", "tag_elements", "create_schedule", "create_elevation", "create_dimension", "route_pipe", "connect_branch", "create_grid", "add_project_parameter", "link_revit_file", "duplicate_view", "apply_view_template", "create_material", "create_type_with_material", "create_layered_type", "create_text_note", "layout_sheet", "move_elements", "copy_elements", "rotate_elements", "create_column", "create_roof", "set_view_style", "create_view_3d", "create_mesh_shape", "set_elements_visibility" };
        private static readonly HashSet<string> BackedUp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public sealed class ChangeInfo { public string Key; public bool Mcp; }
        public static volatile ChangeInfo LastChange;

        /// <summary>Foto de "quien cambio que" antes de algo que se va a revertir (dry_run, lote fallido, encuadre de imagen).
        /// Las transacciones internas se confirman dentro del grupo y disparan DocumentChanged; sin restaurar, el
        /// change_set mostraba cambios inexistentes y undo_last_action podia deshacer trabajo del USUARIO.</summary>
        private sealed class ChangeMark
        {
            private ChangeInfo _last;
            private long[] _added, _modified, _deleted;

            public static ChangeMark Take()
            {
                var j = RpcHandler.Current;
                return new ChangeMark { _last = LastChange, _added = j?.Added.ToArray(), _modified = j?.Modified.ToArray(), _deleted = j?.Deleted.ToArray() };
            }

            public void Restore()
            {
                LastChange = _last;
                var j = RpcHandler.Current;
                if (j == null || _added == null) return;
                Reset(j.Added, _added); Reset(j.Modified, _modified); Reset(j.Deleted, _deleted);
            }

            private static void Reset(HashSet<long> set, long[] values) { set.Clear(); set.UnionWith(values); }
        }

        private static string DocKey(Document d)
        {
            string path = null;
            try { path = d.PathName; } catch { }
            return string.IsNullOrEmpty(path) ? "titulo:" + d.Title : Path.GetFullPath(path);
        }

        /// <summary>Recuerda quien hizo el ultimo cambio al modelo: solo lo hecho por este MCP se puede deshacer.</summary>
        public static void OnDocumentChangedGlobal(object sender, DocumentChangedEventArgs e)
        {
            try
            {
                if (e.Operation == UndoOperation.TransactionGroupRolledBack || e.Operation == UndoOperation.TransactionRolledBack) return;   // no cambio nada
                var names = e.GetTransactionNames();
                bool mcp = e.Operation == UndoOperation.TransactionCommitted && names.Count > 0 &&
                           names.All(n => n != null && n.StartsWith("Claude MCP:", StringComparison.Ordinal));
                LastChange = new ChangeInfo { Key = DocKey(e.GetDocument()), Mcp = mcp };
            }
            catch { }
        }

        private static void RequireBackup(Document doc)
        {
            if (doc.IsFamilyDocument || string.IsNullOrEmpty(doc.PathName)) return;   // sin archivo: nada que proteger
            string key = Path.GetFullPath(doc.PathName);
            lock (BackedUp) { if (BackedUp.Contains(key)) return; }
            throw new RpcException(409, "Este proyecto ya existe en disco (" + key + "). Antes de modificarlo haz backup_project " +
                "(copia de seguridad); asi nunca se pierde tu trabajo. Confirma con el usuario si no lo hizo ya.");
        }

        private static object BackupProject(Document doc, JsonElement p)
        {
            if (doc.IsFamilyDocument) throw new RpcException(400, "backup_project es para proyectos (.rvt), no familias.");
            if (string.IsNullOrEmpty(doc.PathName))
                throw new RpcException(400, "El proyecto aun no esta guardado en disco: no hay archivo que copiar.");
            if (doc.IsWorkshared)
                throw new RpcException(400, "Proyecto con worksharing: haz la copia desde Revit (Guardar como / Copia local).");
            string src = Path.GetFullPath(doc.PathName);
            if (!File.Exists(src)) throw new RpcException(400, "No existe el archivo en disco: " + src);
            string folder;
            if (p.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String)
            {
                var raw = f.GetString().Trim();
                if (!Path.IsPathRooted(raw) || raw.StartsWith(@"\\", StringComparison.Ordinal))
                    throw new RpcException(400, "'folder' debe ser una ruta absoluta local.");
                try { folder = Path.GetFullPath(raw); } catch { throw new RpcException(400, "'folder' no es una ruta valida."); }
            }
            else folder = Path.Combine(Path.GetDirectoryName(src), "_mcp_backups");
            Directory.CreateDirectory(folder);
            string name = Path.GetFileNameWithoutExtension(src) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string dest = Path.Combine(folder, name + ".rvt");
            for (int i = 2; File.Exists(dest); i++) dest = Path.Combine(folder, name + "_" + i + ".rvt");
            File.Copy(src, dest, false);                                   // nunca sobrescribe
            if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(src).Length)
                throw new RpcException(500, "La copia no quedo completa; no modifiques el proyecto.");
            lock (BackedUp) BackedUp.Add(src);
            var res = new Dictionary<string, object>
            {
                ["backup_path"] = dest,
                ["size_mb"] = Math.Round(new FileInfo(dest).Length / 1048576.0, 1),
                ["has_unsaved_changes"] = doc.IsModified,
            };
            if (doc.IsModified) res["note"] = "El proyecto tiene cambios sin guardar; la copia es del ultimo guardado en disco.";
            return res;
        }

        private static object UndoLastAction(UIApplication app, UIDocument uidoc)
        {
            var last = LastChange;
            if (last == null || !last.Mcp || last.Key != DocKey(uidoc.Document))
                throw new RpcException(409, "Lo ultimo que cambio el documento activo no fue una accion de este MCP (o ya se deshizo): " +
                    "no deshago nada para no tocar tu trabajo.");
            var id = RevitCommandId.LookupPostableCommandId(PostableCommand.Undo);
            if (!app.CanPostCommand(id)) throw new RpcException(409, "Revit no puede deshacer ahora (hay un comando activo).");
            LastChange = new ChangeInfo { Key = last.Key, Mcp = false };   // evita un segundo deshacer encadenado
            app.PostCommand(id);
            return new Dictionary<string, object>
            {
                ["undo_requested"] = true,
                ["note"] = "Deshacer pedido; Revit lo aplica al terminar esta llamada. Comprueba el resultado con una consulta.",
            };
        }

        private static object ListFloorTypes(Document doc)
        {
            using (var col = new FilteredElementCollector(doc).OfClass(typeof(FloorType)))
            {
                return col.Cast<FloorType>().Select(t => new Dictionary<string, object>
                {
                    ["id"] = t.Id.Value,
                    ["name"] = t.Name,
                    ["thickness_m"] = Math.Round(t.GetCompoundStructure()?.GetWidth() * FtToM ?? 0, 4),
                }).OrderBy(d => (string)d["name"]).ToList();
            }
        }

        /// <summary>Lee 'points' ([[x,y], ...] en metros) y comprueba que forme un poligono simple.</summary>
        private static List<XYZ> GetBoundary(JsonElement p, string key, double z)
        {
            if (!p.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new RpcException(400, "Falta o es invalido '" + key + "' (lista de puntos [x, y] en metros).");
            int count = arr.GetArrayLength();
            if (count < 3) throw new RpcException(400, "El contorno necesita al menos 3 puntos.");
            if (count > MaxBoundaryPoints) throw new RpcException(400, "El contorno admite como maximo " + MaxBoundaryPoints + " puntos.");

            var pts = new List<double[]>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2 ||
                    item.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.Number))
                    throw new RpcException(400, "Cada punto del contorno debe ser [x, y] numerico.");
                var xs = item.EnumerateArray().Select(e => e.GetDouble()).ToArray();
                if (xs.Any(v => double.IsNaN(v) || Math.Abs(v) > 10000))
                    throw new RpcException(400, "Punto fuera de rango (|valor| <= 10000 m).");
                pts.Add(xs);
            }
            // Si el ultimo repite el primero, se descarta (el contorno se cierra solo).
            if (pts.Count > 3 && Math.Abs(pts[0][0] - pts[pts.Count - 1][0]) < 1e-9 && Math.Abs(pts[0][1] - pts[pts.Count - 1][1]) < 1e-9)
                pts.RemoveAt(pts.Count - 1);

            const double minLenM = 0.01;
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                if (Math.Sqrt(Math.Pow(a[0] - b[0], 2) + Math.Pow(a[1] - b[1], 2)) < minLenM)
                    throw new RpcException(400, "Hay dos puntos consecutivos casi iguales (menos de 1 cm).");
            }
            // Sin autointersecciones: ningun par de lados no adyacentes puede cruzarse (se revisa ANTES del
            // area: una "pajarita" tiene area firmada 0).
            for (int i = 0; i < pts.Count; i++)
                for (int j = i + 1; j < pts.Count; j++)
                {
                    if (j == i + 1 || (i == 0 && j == pts.Count - 1)) continue;
                    if (SegmentsIntersect(pts[i], pts[(i + 1) % pts.Count], pts[j], pts[(j + 1) % pts.Count]))
                        throw new RpcException(400, "El contorno se cruza a si mismo (lados " + (i + 1) + " y " + (j + 1) + ").");
                }
            double area2 = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i]; var b = pts[(i + 1) % pts.Count];
                area2 += a[0] * b[1] - b[0] * a[1];
            }
            if (Math.Abs(area2) < 1e-6) throw new RpcException(400, "El contorno no encierra area (puntos alineados).");
            return pts.Select(q => new XYZ(q[0] / FtToM, q[1] / FtToM, z)).ToList();
        }

        private static bool SegmentsIntersect(double[] a, double[] b, double[] c, double[] d)
        {
            double Cross(double[] o, double[] u, double[] v) => (u[0] - o[0]) * (v[1] - o[1]) - (u[1] - o[1]) * (v[0] - o[0]);
            double d1 = Cross(c, d, a), d2 = Cross(c, d, b), d3 = Cross(a, b, c), d4 = Cross(a, b, d);
            if (((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0))) return true;
            bool On(double[] p1, double[] p2, double[] q) =>
                Math.Min(p1[0], p2[0]) <= q[0] + 1e-9 && q[0] <= Math.Max(p1[0], p2[0]) + 1e-9 &&
                Math.Min(p1[1], p2[1]) <= q[1] + 1e-9 && q[1] <= Math.Max(p1[1], p2[1]) + 1e-9;
            if (Math.Abs(d1) < 1e-9 && On(c, d, a)) return true;
            if (Math.Abs(d2) < 1e-9 && On(c, d, b)) return true;
            if (Math.Abs(d3) < 1e-9 && On(a, b, c)) return true;
            if (Math.Abs(d4) < 1e-9 && On(a, b, d)) return true;
            return false;
        }

        private static object CreateFloor(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            var pts = GetBoundary(p, "boundary", level.Elevation);
            var holes = new List<List<XYZ>>();
            if (p.TryGetProperty("holes", out var hs) && hs.ValueKind == JsonValueKind.Array)
            {
                if (hs.GetArrayLength() > 50) throw new RpcException(400, "'holes' admite como maximo 50 huecos.");
                int hi = 0;
                foreach (var hole in hs.EnumerateArray())
                {
                    hi++;
                    var wrapper = JsonDocument.Parse("{\"h\":" + hole.GetRawText() + "}").RootElement;
                    List<XYZ> hp;
                    try { hp = GetBoundary(wrapper, "h", level.Elevation); }
                    catch (RpcException ex) { throw new RpcException(400, "hueco " + hi + ": " + ex.Message); }
                    foreach (var q in hp) if (!PointInPolygon(q, pts)) throw new RpcException(400, "El hueco " + hi + " no esta dentro del contorno del piso.");
                    holes.Add(hp);
                }
            }

            ElementId typeId;
            if (p.TryGetProperty("floor_type", out var ft) && ft.ValueKind == JsonValueKind.String)
            {
                var wanted = ft.GetString();
                var type = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                    .FirstOrDefault(t => string.Equals(t.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (type == null) throw new RpcException(400, "No existe el tipo de piso '" + wanted + "'. Usa list_floor_types.");
                typeId = type.Id;
            }
            else
            {
                typeId = doc.GetDefaultElementTypeId(ElementTypeGroup.FloorType);
                if (typeId == ElementId.InvalidElementId)
                    throw new RpcException(400, "El proyecto no tiene tipo de piso por defecto; indica 'floor_type'.");
            }

            return InTransaction(doc, "Claude MCP: create_floor", () =>
            {
                var loop = new CurveLoop();
                for (int i = 0; i < pts.Count; i++)
                    loop.Append(Line.CreateBound(pts[i], pts[(i + 1) % pts.Count]));
                var loops = new List<CurveLoop> { loop };
                foreach (var hp in holes)
                {
                    var hl = new CurveLoop();
                    for (int i = 0; i < hp.Count; i++) hl.Append(Line.CreateBound(hp[i], hp[(i + 1) % hp.Count]));
                    loops.Add(hl);
                }
                var floor = Floor.Create(doc, loops, typeId, level.Id);
                doc.Regenerate();   // sin esto el area calculada aun no existe
                return new Dictionary<string, object>
                {
                    ["id"] = floor.Id.Value,
                    ["type"] = floor.FloorType.Name,
                    ["level"] = level.Name,
                    ["area_m2"] = Math.Round(floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED).AsDouble() * SqFtToSqM, 3),
                };
            });
        }

        /// <summary>Fase de la vista activa (si la tiene) o la ultima del proyecto.</summary>
        private static Phase CurrentPhase(Document doc)
        {
            var id = doc.ActiveView?.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId();
            if (id != null && id != ElementId.InvalidElementId && doc.GetElement(id) is Phase ph) return ph;
            return doc.Phases.Cast<Phase>().LastOrDefault();
        }

        private static Dictionary<string, object> RoomInfo(Room r)
        {
            return new Dictionary<string, object>
            {
                ["id"] = r.Id.Value,
                ["number"] = r.Number,
                ["name"] = r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                ["level"] = r.Level?.Name,
                ["area_m2"] = Math.Round(r.Area * SqFtToSqM, 3),
            };
        }

        private static object CreateRoom(Document doc, JsonElement p)
        {
            var level = GetElement(doc, GetLong(p, "level_id")) as Level;
            if (level == null) throw new RpcException(400, "level_id no es un nivel.");
            bool hasPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .Any(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == level.Id);
            if (!hasPlan)
                throw new RpcException(400, "El nivel '" + level.Name + "' no tiene vista de planta; Revit solo crea habitaciones en niveles con planta. Usa otro nivel (list_levels / list_views).");
            bool hasPoint = p.TryGetProperty("point", out var pt) && pt.ValueKind != JsonValueKind.Null;
            string name = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            string number = p.TryGetProperty("number", out var nu) && nu.ValueKind == JsonValueKind.String ? nu.GetString() : null;

            if (!hasPoint)
            {
                if (name != null || number != null)
                    throw new RpcException(400, "Sin 'point' se crean habitaciones automaticas en todos los recintos cerrados; 'name'/'number' solo valen con 'point'.");
                var phase = CurrentPhase(doc);
                return InTransaction(doc, "Claude MCP: create_room (auto)", () =>
                {
                    var created = phase != null ? doc.Create.NewRooms2(level, phase) : doc.Create.NewRooms2(level);
                    doc.Regenerate();   // el area de las habitaciones nuevas aun no esta calculada
                    var all = created.Select(id => doc.GetElement(id)).OfType<Room>().ToList();
                    // NewRooms2 puede dejar habitaciones sin area (sin colocar): se eliminan para no ensuciar el modelo.
                    var rooms = all.Where(r => r.Area > 0).Select(RoomInfo).ToList();   // antes de borrar nada
                    var empty = all.Where(r => r.Area <= 0).Select(r => r.Id).ToList();
                    if (empty.Count > 0) doc.Delete(empty);
                    if (rooms.Count == 0)
                        throw new RpcException(400, "No hay recintos cerrados sin habitacion en '" + level.Name + "'. Cierra los muros o usa 'point'.");
                    return new Dictionary<string, object> { ["created"] = rooms.Count, ["rooms"] = rooms };
                });
            }

            var xy = GetPoint(p, "point", 0);
            string shown = "[" + Math.Round(xy.X * FtToM, 3) + ", " + Math.Round(xy.Y * FtToM, 3) + "]";
            var probe = new XYZ(xy.X, xy.Y, level.Elevation + 0.5);
            foreach (var existing in new FilteredElementCollector(doc).OfClass(typeof(SpatialElement)).OfType<Room>())
            {
                if (existing.Area <= 0 || existing.LevelId != level.Id) continue;
                bool inside = false;
                try { inside = existing.IsPointInRoom(probe); } catch { }
                if (inside)
                    throw new RpcException(400, "Ya existe la habitacion '" + existing.Number + " " +
                        existing.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() + "' (id " + existing.Id.Value + ") en el punto " + shown + ".");
            }
            return InTransaction(doc, "Claude MCP: create_room", () =>
            {
                var room = doc.Create.NewRoom(level, new UV(xy.X, xy.Y));
                if (room == null || room.Area <= 0)
                    throw new RpcException(400, "El punto " + shown + " no esta dentro de un recinto cerrado por muros (u otros limites de habitacion) en '" + level.Name + "'.");
                if (number != null) room.Number = number;
                if (name != null) room.get_Parameter(BuiltInParameter.ROOM_NAME)?.Set(name);
                double rb = OptNum(p, "base_offset_m", double.NaN), rh = OptNum(p, "height_m", double.NaN);
                if (!double.IsNaN(rb)) room.BaseOffset = rb / FtToM;
                if (!double.IsNaN(rh)) { room.UpperLimit = level; room.LimitOffset = ((double.IsNaN(rb) ? room.BaseOffset * FtToM : rb) + rh) / FtToM; }
                if (!double.IsNaN(rb) || !double.IsNaN(rh)) doc.Regenerate();
                return RoomInfo(room);
            });
        }

        private static object CreateSheet(Document doc, JsonElement p)
        {
            var number = GetString(p, "number");
            var name = GetString(p, "name");
            if (new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Any(s => string.Equals(s.SheetNumber, number, StringComparison.OrdinalIgnoreCase)))
                throw new RpcException(400, "Ya existe una lamina con el numero '" + number + "'.");
            var tbName = OptStr(p, "title_block");
            var tbId = tbName != null ? TitleBlockId(doc, tbName) : ElementId.InvalidElementId;
            return InTransaction(doc, "Claude MCP: create_sheet", () =>
            {
                var sheet = ViewSheet.Create(doc, tbId);   // sin cajetin si no se pide uno
                sheet.SheetNumber = number;
                sheet.Name = name;
                return new Dictionary<string, object>
                    { ["id"] = sheet.Id.Value, ["number"] = sheet.SheetNumber, ["name"] = sheet.Name };
            });
        }

        // ---- utilidades
        private static T InTransaction<T>(Document doc, string name, Func<T> action)
        {
            using (var tx = new Transaction(doc, name))
            {
                tx.Start();
                var opts = tx.GetFailureHandlingOptions();
                opts.SetFailuresPreprocessor(new QuietFailures());
                opts.SetForcedModalHandling(false);   // sin dialogo de error aunque haya fallos no ignorables
                opts.SetClearAfterRollback(true);
                tx.SetFailureHandlingOptions(opts);
                try
                {
                    var result = action();
                    if (tx.Commit() != TransactionStatus.Committed)
                    {
                        var f = RpcHandler.Current;
                        string why = f != null && f.Failures.Count > 0 ? " Motivo: " + string.Join(" | ", f.Failures.Distinct()) : "";
                        throw new RpcException(400, "Revit cancelo la operacion (error del modelo); no se hizo ningun cambio." + why);
                    }
                    return result;
                }
                catch
                {
                    if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
                    throw;
                }
            }
        }

        private sealed class QuietFailures : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
            {
                foreach (var msg in accessor.GetFailureMessages())
                {
                    if (msg.GetSeverity() == FailureSeverity.Warning) { accessor.DeleteWarning(msg); continue; }
                    var job = RpcHandler.Current;
                    if (job != null) lock (job.Failures) job.Failures.Add(msg.GetDescriptionText());
                }
                if (accessor.GetSeverity() >= FailureSeverity.Error)
                {
                    Log.Write("Preprocessor: error -> ProceedWithRollBack");
                    return FailureProcessingResult.ProceedWithRollBack;
                }
                return FailureProcessingResult.Continue;
            }
        }

        private static Dictionary<string, object> Summary(Element el)
        {
            string name = null;
            try { name = el.Name; } catch { }
            return new Dictionary<string, object>
            {
                ["id"] = el.Id.Value,
                ["unique_id"] = el.UniqueId,
                ["category"] = el.Category?.Name,
                ["name"] = name,
            };
        }

        private static object ParamValue(Parameter prm)
        {
            switch (prm.StorageType)
            {
                case StorageType.String: return prm.AsString();
                case StorageType.Integer: return prm.AsValueString() ?? (object)prm.AsInteger();
                case StorageType.Double: return prm.AsValueString() ?? (object)prm.AsDouble();
                case StorageType.ElementId: return prm.AsValueString() ?? (object)prm.AsElementId().Value;
                default: return null;
            }
        }

        private static BuiltInCategory ResolveCategory(string name)
        {
            var raw = CategoryAlias(name.Trim());
            var full = raw.StartsWith("OST_", StringComparison.OrdinalIgnoreCase) ? raw : "OST_" + raw;
            if (Enum.TryParse<BuiltInCategory>(full, true, out var bic) && Enum.IsDefined(typeof(BuiltInCategory), bic))
                return bic;
            throw new RpcException(400, "Categoria desconocida: '" + raw + "'. Usa p. ej. Walls, Doors, Windows, Floors, Rooms.");
        }

        private static Element GetElement(Document doc, long id)
        {
            var el = doc.GetElement(new ElementId(id));
            if (el == null) throw new RpcException(400, "No existe un elemento con id " + id + ".");
            return el;
        }

        private static int Limit(JsonElement p)
        {
            if (p.TryGetProperty("limit", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
                return Math.Max(1, Math.Min(n, MaxLimit));
            return DefaultLimit;
        }

        private static long GetLong(JsonElement p, string key)
        {
            if (!p.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n))
                throw new RpcException(400, "Falta o es invalido '" + key + "'.");
            return n;
        }

        private static string GetString(JsonElement p, string key)
        {
            if (!p.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                throw new RpcException(400, "Falta o es invalido '" + key + "'.");
            return v.GetString();
        }

        private static List<long> GetIds(JsonElement p, string key, int max)
        {
            if (!p.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
                throw new RpcException(400, "Falta o es invalido '" + key + "'.");
            var ids = new List<long>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var n))
                    throw new RpcException(400, "'" + key + "' debe contener solo enteros.");
                ids.Add(n);
                if (ids.Count > max) throw new RpcException(400, "'" + key + "' admite como maximo " + max + " ids.");
            }
            if (ids.Count == 0) throw new RpcException(400, "'" + key + "' no puede estar vacio.");
            return ids;
        }
    }
}
