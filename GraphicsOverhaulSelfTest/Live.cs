// Graphics Overhaul self-test, mode live: a game left open for look tuning (the owner, 2026-12-16: "agreed on live tuning
// approach"; a test run per tweak waited an hour or more for one picture). The session reads commands from files and answers
// in files, so a change and its picture take seconds:
//   <game>/GraphicsOverhaulSelfTest-live/in/<id>.cmd    one command line, written whole (a temp file renamed)
//   <game>/GraphicsOverhaulSelfTest-live/out/<id>.txt   "ok ..." or "error ...", written whole
// scratch/graphics-overhaul/live.sh sends one and prints the answer. Commands ("help" lists them):
//   spots | goto <spot> | stand x y z | pin ex ey ez lx ly lz | unpin | where
//   time <deg> | weather clear|light fog|heavy fog|light|storm | clouds clear|auto | freeze on|off
//   cfg <section> <key> [value] | get <_field.member...> | set <_field.member...> <value> | dump <_field[.member...]>
//   mat <name part> <property> [value] | shadermat <shader name part> <property> <value> | global <property> <value>
//   shot <name> | wait <s> | frames <n> | quit
// Everything set is undone at the end (quit, or the run's timeout), in reverse.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using ModdingToolkit;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private readonly List<Action> _liveUndo = new List<Action>();

        private IEnumerator Live()
        {
            string dir = Path.Combine(Paths.GameRootPath, typeof(SelfTest).Assembly.GetName().Name + "-live");
            string inDir = Path.Combine(dir, "in"), outDir = Path.Combine(dir, "out");
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception e) { Info($"live: couldn't clear {dir}: {e.Message}"); }
            Directory.CreateDirectory(inDir);
            Directory.CreateDirectory(outDir);
            _restore.Add(LiveUndo);
            FreezeClock();
            _light1d = ModField("_lighting");
            File.WriteAllText(Path.Combine(dir, "ready.txt"), $"ready {DateTime.Now:HH:mm:ss}\n");
            Info($"live: ready, commands in {inDir}");
            bool quit = false;
            while (!quit)
            {
                string[] files;
                try { files = Directory.GetFiles(inDir, "*.cmd"); } catch { files = new string[0]; }
                Array.Sort(files, StringComparer.Ordinal);
                foreach (var f in files)
                {
                    string id = Path.GetFileNameWithoutExtension(f), line;
                    try { line = File.ReadAllText(f).Trim(); File.Delete(f); }
                    catch (Exception e) { Info($"live: can't read {f}: {e.Message}"); continue; }
                    Info($"live> {line}");
                    string answer = null;
                    if (line == "quit") { quit = true; answer = "ok quitting"; }
                    else yield return LiveSafe(LiveExec(line, a => answer = a), e => answer = "error " + e.GetType().Name + ": " + e.Message);
                    answer = answer ?? "ok";
                    Info($"live< {answer.Split('\n')[0]}");
                    try
                    {
                        string tmp = Path.Combine(outDir, id + ".tmp");
                        File.WriteAllText(tmp, answer + "\n");
                        File.Move(tmp, Path.Combine(outDir, id + ".txt"));
                    }
                    catch (Exception e) { Info($"live: can't answer {id}: {e.Message}"); }
                    if (quit) break;
                }
                yield return Wait(0.1f);
            }
            LiveUndo();
            Check("live: the session ended on quit", true);
        }

        private void LiveUndo()
        {
            for (int i = _liveUndo.Count - 1; i >= 0; i--)
                try { _liveUndo[i](); } catch (Exception e) { Info($"live: an undo failed: {e.Message}"); }
            _liveUndo.Clear();
        }

        // Runs a command's coroutine, nested ones unrolled here, so an exception answers "error" and the session goes on
        // (the kit's Guard would end the whole mode).
        private static IEnumerator LiveSafe(IEnumerator e, Action<Exception> fail)
        {
            var stack = new Stack<IEnumerator>();
            stack.Push(e);
            while (stack.Count > 0)
            {
                var top = stack.Peek();
                bool more;
                try { more = top.MoveNext(); }
                catch (Exception ex) { fail(ex); yield break; }
                if (!more) { stack.Pop(); continue; }
                if (top.Current is IEnumerator nested) { stack.Push(nested); continue; }
                yield return top.Current;
            }
        }

        private static string[] LiveSplit(string line)
        {
            var parts = new List<string>();
            var cur = new System.Text.StringBuilder();
            bool q = false, any = false;
            foreach (char ch in line)
            {
                if (ch == '"') { q = !q; any = true; continue; }
                if (char.IsWhiteSpace(ch) && !q) { if (any || cur.Length > 0) parts.Add(cur.ToString()); cur.Clear(); any = false; continue; }
                cur.Append(ch);
            }
            if (any || cur.Length > 0) parts.Add(cur.ToString());
            return parts.ToArray();
        }

        private static float F(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        private static string S(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);
        private static string S(Vector3 v) => $"{S(v.x)} {S(v.y)} {S(v.z)}";

        private IEnumerator LiveExec(string line, Action<string> answer)
        {
            var a = LiveSplit(line);
            if (a.Length == 0) { answer("error empty"); yield break; }
            string cmd = a[0].ToLowerInvariant();
            switch (cmd)
            {
                case "help":
                    answer("ok spots | goto <spot> | stand x y z | pin ex ey ez lx ly lz | unpin | where | time <deg> | sun | weather clear|light fog|heavy fog|light|storm | " +
                           "clouds clear|auto | freeze on|off | cfg <section> <key> [value] | get <_field.member> | set <_field.member> <value> | dump <_field> | " +
                           "mat <name part> <prop> [value] | shadermat <shader part> <prop> <value> | global <prop> <value> | find <name part> [x y z] | shot <name> | wait <s> | frames <n> | quit");
                    yield break;
                case "spots":
                    answer("ok " + string.Join(", ", IslandSpots.Concat(InteriorSpots).Select(s => s.Name)));
                    yield break;
                case "goto":
                {
                    var s = IslandSpots.Concat(InteriorSpots).FirstOrDefault(x => x.Name.Equals(a.ElementAtOrDefault(1) ?? "", StringComparison.OrdinalIgnoreCase));
                    if (s == null) { answer("error no such spot (spots lists them)"); yield break; }
                    yield return MoveTo(s.Stand);
                    yield return Pin(s.Eye, s.Look);
                    answer($"ok {s.Name}: eye {S(s.Eye)}, look {S(s.Look)}");
                    yield break;
                }
                case "stand":
                    yield return MoveTo(new Vector3(F(a[1]), F(a[2]), F(a[3])));
                    answer("ok");
                    yield break;
                case "pin":
                {
                    var eye = new Vector3(F(a[1]), F(a[2]), F(a[3]));
                    var look = new Vector3(F(a[4]), F(a[5]), F(a[6]));
                    if (a.Length > 7 && a[7] == "move") yield return MoveTo(eye);
                    yield return Pin(eye, look);
                    answer("ok");
                    yield break;
                }
                case "unpin":
                    Unpin();
                    answer("ok");
                    yield break;
                case "where":
                {
                    var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
                    answer(cam ? $"ok camera {S(cam.transform.position)} forward {S(cam.transform.forward)}, time {S(ModTime.TimeOfDay)}, day {ModTime.IsDay}, {cam.pixelWidth}x{cam.pixelHeight}"
                               : "error no camera");
                    yield break;
                }
                case "sun":
                {
                    // The sun's direction of travel (from the sun toward the ground) and its height, to aim a view at a sunlit patch.
                    var sun = RenderSettings.sun;
                    if (!sun) { answer("error no sun light"); yield break; }
                    var f = sun.transform.forward;
                    answer($"ok sun travels {S(f)}, elevation {S(Mathf.Asin(-f.y) * Mathf.Rad2Deg)} deg, intensity {S(sun.intensity)}, shadows {sun.shadows}, time {S(ModTime.TimeOfDay)}");
                    yield break;
                }
                case "time":
                    yield return SetTimeAndWait(F(a[1]));
                    answer($"ok time {S(ModTime.TimeOfDay)}");
                    yield break;
                case "freeze":
                {
                    float was = Time.timeScale;
                    Time.timeScale = a.ElementAtOrDefault(1) == "off" ? 1f : 0f;
                    _liveUndo.Add(() => Time.timeScale = was);
                    answer($"ok timeScale {Time.timeScale}");
                    yield break;
                }
                case "weather":
                {
                    string kind = string.Join(" ", a.Skip(1)).ToLowerInvariant();
                    if (!UnitySingleton<WeatherSystem>.InstanceExists) { answer("error no weather here"); yield break; }
                    var ws = UnitySingleton<WeatherSystem>.Instance;
                    var all = ws.GetAllWeatherData() ?? new WeatherData[0];
                    int was = Array.IndexOf(all, ws.GetCurrentWeatherData());
                    int wi;
                    switch (kind)
                    {
                        case "clear": wi = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 1000f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm); break;
                        case "light fog": wi = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance > 600f && w.data.fogEndDistance <= 1000f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm); break;
                        case "heavy fog": wi = Array.FindIndex(all, w => w?.data != null && w.data.fogEndDistance <= 600f && w.data.rainState == WeatherIntensity.None && !w.data.bIsStorm); break;
                        case "light": wi = Array.FindIndex(all, w => w?.data != null && w.data.rainState == WeatherIntensity.Light && !w.data.bIsStorm); break;
                        case "storm": wi = Array.FindIndex(all, w => w?.data != null && w.data.bIsStorm); break;
                        default: answer("error weather clear|light fog|heavy fog|light|storm"); yield break;
                    }
                    if (wi < 0) { answer($"error no {kind} weather in this build"); yield break; }
                    ws.ServerSetWeatherByIndex(wi, true);
                    if (was >= 0) _liveUndo.Add(() => { if (UnitySingleton<WeatherSystem>.InstanceExists) UnitySingleton<WeatherSystem>.Instance.ServerSetWeatherByIndex(was, true); });
                    var clouds = ModField("_clouds");
                    if (clouds != null) { Force(clouds, null); clouds.GetType().GetMethod("Snap")?.Invoke(clouds, null); }
                    yield return Wait(4f);
                    answer($"ok weather {wi} ({kind})");
                    yield break;
                }
                case "clouds":
                {
                    var clouds = ModField("_clouds");
                    if (clouds == null) { answer("error no clouds"); yield break; }
                    Force(clouds, a.ElementAtOrDefault(1) == "clear" ? G1Clear : null);
                    _liveUndo.Add(() => Force(clouds, null));
                    answer("ok");
                    yield break;
                }
                case "cfg":
                {
                    if (a.Length < 3) { answer("error cfg <section> <key> [value]"); yield break; }
                    var e = ModConfig(a[1], a[2]);
                    if (e == null) { answer("error no such setting"); yield break; }
                    if (a.Length > 3)
                    {
                        string was = e.GetSerializedValue();
                        e.SetSerializedValue(string.Join(" ", a.Skip(3)));
                        _liveUndo.Add(() => e.SetSerializedValue(was));
                        yield return Frames(2);
                    }
                    answer($"ok {a[1]}.{a[2]} = {e.GetSerializedValue()}");
                    yield break;
                }
                case "get":
                case "set":
                {
                    if (a.Length < 2) { answer($"error {cmd} <_field.member...>{(cmd == "set" ? " <value>" : "")}"); yield break; }
                    var path = a[1].Split('.');
                    object o = ModField(path[0]);
                    if (o == null) { answer($"error no mod field {path[0]}"); yield break; }
                    for (int i = 1; i < path.Length - 1; i++)
                    {
                        o = LiveMember(o, path[i], out _, out _);
                        if (o == null) { answer($"error {path[i]} is null or missing"); yield break; }
                    }
                    if (path.Length == 1) { answer("ok " + o); yield break; }
                    string last = path[path.Length - 1];
                    var val = LiveMember(o, last, out var type, out var setter);
                    if (type == null) { answer($"error no member {last} on {o.GetType().Name}"); yield break; }
                    if (cmd == "get") { answer($"ok {LiveShow(val)}"); yield break; }
                    if (setter == null) { answer($"error {last} is read-only"); yield break; }
                    var nv = LiveParse(string.Join(" ", a.Skip(2)), type);
                    setter(nv);
                    var target = o;
                    _liveUndo.Add(() => setter(val));
                    yield return Frames(2);
                    answer($"ok {a[1]}: {LiveShow(val)} -> {LiveShow(LiveMember(target, last, out _, out _))}");
                    yield break;
                }
                case "dump":
                {
                    var path = a.ElementAtOrDefault(1)?.Split('.');
                    object o = path != null ? ModField(path[0]) : null;
                    for (int i = 1; o != null && path != null && i < path.Length; i++) o = LiveMember(o, path[i], out _, out _);
                    if (o == null) { answer("error nothing there"); yield break; }
                    var t = o.GetType();
                    var lines = new List<string>();
                    foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
                        lines.Add($"{f.Name} ({f.FieldType.Name}) = {LiveShow(f.GetValue(o))}");
                    foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
                    {
                        string v;
                        try { v = LiveShow(p.GetValue(o)); } catch (Exception ex) { v = "(" + ex.GetType().Name + ")"; }
                        lines.Add($"{p.Name} ({p.PropertyType.Name}{(p.CanWrite && p.SetMethod != null && p.SetMethod.IsPublic ? "" : ", read-only")}) = {v}");
                    }
                    answer("ok " + t.Name + "\n" + string.Join("\n", lines));
                    yield break;
                }
                case "mat":
                case "shadermat":
                {
                    if (a.Length < 3) { answer($"error {cmd} <name part> <property> [value]"); yield break; }
                    bool byShader = cmd == "shadermat";
                    var hits = Resources.FindObjectsOfTypeAll<Material>()
                        .Where(m => m && (byShader ? m.shader && m.shader.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0
                                                   : m.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0) && m.HasProperty(a[2])).ToList();
                    if (hits.Count == 0) { answer("error no loaded material matches with that property"); yield break; }
                    if (a.Length < 4)
                    {
                        answer("ok " + string.Join("; ", hits.Take(12).Select(m => $"{m.name} [{m.shader?.name}] {a[2]} = {LiveMatValue(m, a[2])}")) + (hits.Count > 12 ? $"; and {hits.Count - 12} more" : ""));
                        yield break;
                    }
                    string value = string.Join(" ", a.Skip(3));
                    foreach (var m in hits)
                    {
                        var mm = m;
                        if (value.Contains(","))
                        {
                            var was = m.GetColor(a[2]);
                            var c = value.Split(',').Select(F).ToArray();
                            m.SetColor(a[2], new Color(c[0], c[1], c[2], c.Length > 3 ? c[3] : 1f));
                            _liveUndo.Add(() => { if (mm) mm.SetColor(a[2], was); });
                        }
                        else
                        {
                            float was = m.GetFloat(a[2]);
                            m.SetFloat(a[2], F(value));
                            _liveUndo.Add(() => { if (mm) mm.SetFloat(a[2], was); });
                        }
                    }
                    yield return Frames(2);
                    answer($"ok {hits.Count} materials: {string.Join(", ", hits.Select(m => m.name).Distinct().Take(8))}");
                    yield break;
                }
                case "global":
                {
                    if (a.Length < 3) { answer("error global <property> <value>"); yield break; }
                    float was = Shader.GetGlobalFloat(a[1]);
                    Shader.SetGlobalFloat(a[1], F(a[2]));
                    _liveUndo.Add(() => Shader.SetGlobalFloat(a[1], was));
                    answer($"ok {a[1]}: {S(was)} -> {a[2]}");
                    yield break;
                }
                case "shot":
                {
                    string name = new string((a.ElementAtOrDefault(1) ?? "shot").Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-').ToArray());
                    Directory.CreateDirectory(ShotDir);
                    string file = Path.Combine(ShotDir, $"live-{name}.png");
                    if (File.Exists(file)) File.Delete(file);
                    yield return new WaitForEndOfFrame();
                    ScreenCapture.CaptureScreenshot(file);
                    float t0 = Time.realtimeSinceStartup;
                    long size = -1;
                    while (Time.realtimeSinceStartup - t0 < 5f)
                    {
                        yield return null;
                        if (!File.Exists(file)) continue;
                        long now = new FileInfo(file).Length;
                        if (now > 0 && now == size) break;
                        size = now;
                    }
                    answer(File.Exists(file) ? $"ok {file}" : "error no picture written");
                    yield break;
                }
                case "find":
                {
                    // find <name part> [x y z]: the nearest loaded objects whose name has it (to the point, or the camera), with their
                    // position, forward and parent.
                    if (a.Length < 2) { answer("error find <name part> [x y z]"); yield break; }
                    var cam = ModCameras.All.FirstOrDefault(c => c.LocalPlayerId == 0)?.Camera;
                    Vector3 at = a.Length >= 5 ? new Vector3(F(a[2]), F(a[3]), F(a[4])) : cam ? cam.transform.position : Vector3.zero;
                    var hits = UnityEngine.Object.FindObjectsOfType<Transform>()
                        .Where(t => t.name.IndexOf(a[1], StringComparison.OrdinalIgnoreCase) >= 0)
                        .OrderBy(t => (t.position - at).sqrMagnitude).Take(8)
                        .Select(t => $"{t.name} under '{(t.parent ? t.parent.name : "-")}' at {S(t.position)} fwd {S(t.forward)} ({S((t.position - at).magnitude)} m)");
                    answer("ok " + string.Join("\n", hits));
                    yield break;
                }
                case "wait":
                    yield return Wait(F(a[1]));
                    answer("ok");
                    yield break;
                case "frames":
                    yield return Frames(int.Parse(a[1], CultureInfo.InvariantCulture));
                    answer("ok");
                    yield break;
                default:
                    answer($"error unknown command '{cmd}' (help lists them)");
                    yield break;
            }
        }

        private static string LiveMatValue(Material m, string prop)
        {
            try
            {
                var c = m.GetColor(prop);
                float f = m.GetFloat(prop);
                return c != Color.clear && c.r != f ? $"({S(c.r)}, {S(c.g)}, {S(c.b)}, {S(c.a)})" : S(f);
            }
            catch { return "?"; }
        }

        // A field or property of o by name (public or not): its value, type and a setter (null if read-only).
        private static object LiveMember(object o, string name, out Type type, out Action<object> setter)
        {
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            if (o is IDictionary dict && dict.Contains(name))
            {
                // A dictionary's entry by its key (the emission classes: get _emission.Classes.lamphead.Kelvin); read-only itself.
                var v = dict[name];
                type = v?.GetType() ?? typeof(object); setter = null;
                return v;
            }
            var t = o.GetType();
            var f = t.GetField(name, all);
            if (f != null)
            {
                type = f.FieldType;
                setter = f.IsInitOnly || f.IsLiteral ? (Action<object>)null : v => f.SetValue(o, v);
                return f.GetValue(o);
            }
            var p = t.GetProperty(name, all);
            if (p != null && p.GetIndexParameters().Length == 0)
            {
                type = p.PropertyType;
                var sm = p.GetSetMethod(true);
                setter = sm != null ? v => p.SetValue(o, v) : (Action<object>)null;
                return p.CanRead ? p.GetValue(o) : null;
            }
            type = null; setter = null;
            return null;
        }

        private static object LiveParse(string s, Type t)
        {
            if (t == typeof(string)) return s;
            if (t == typeof(float)) return F(s);
            if (t == typeof(double)) return double.Parse(s, CultureInfo.InvariantCulture);
            if (t == typeof(int)) return int.Parse(s, CultureInfo.InvariantCulture);
            if (t == typeof(bool)) return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("on", StringComparison.OrdinalIgnoreCase);
            if (t.IsEnum) return Enum.Parse(t, s, true);
            var n = s.Split(new[] { ',', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(F).ToArray();
            if (t == typeof(Vector3)) return new Vector3(n[0], n[1], n[2]);
            if (t == typeof(Vector4)) return new Vector4(n[0], n[1], n[2], n[3]);
            if (t == typeof(Color)) return new Color(n[0], n[1], n[2], n.Length > 3 ? n[3] : 1f);
            if (Nullable.GetUnderlyingType(t) is Type u) return s == "null" ? null : LiveParse(s, u);
            throw new ArgumentException($"can't set a {t.Name} from text");
        }

        private static string LiveShow(object v)
        {
            switch (v)
            {
                case null: return "null";
                case float f: return S(f);
                case Vector3 v3: return $"({S(v3)})";
                case Color c: return $"({S(c.r)}, {S(c.g)}, {S(c.b)}, {S(c.a)})";
                case string s: return '"' + s + '"';
                case IDictionary d: return $"{d.GetType().Name} of {d.Count}";
                case ICollection c: return $"{c.GetType().Name} of {c.Count}";
                default: return v.ToString();
            }
        }
    }
}
