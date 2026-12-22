using System.Numerics;
using System.Text;
using System.Text.Json;
using ImGuiNET;
using MVoxel.Core;
using MVoxel.Editor.Rendering.Vulkan;
using MVoxel.Editor.Settings;

namespace MVoxel.Editor;

internal sealed partial class ImGuiEditorWindow
{
    private static EditorCommandEntry[] InputCommands() =>
    [
        new("ui.input", UiText.Get("界面"), UiText.Get("模拟编辑器输入"),
            UiText.Get("仅向编辑器 ImGui 窗口逐帧提交操作。返回序列号，用 ui.input.status 查看进度。"),
            [
                Param("space", "string", false, "window (default) / viewport / scene / render"),
                Param("steps", "object[]", true, "type: move/down/up/click/doubleClick/drag (x,y,button,toX,toY,frames), wheel (x,y,dx,dy), press/keyDown/keyUp (key), text (text), wait (frames). Optional space, modifiers: [Ctrl,Shift,Alt,Super]. For click/doubleClick use exact label plus optional window and id from ui.inspect instead of x,y. Requires one enabled hoverable match."),
            ]),
        new("ui.input.status", UiText.Get("界面"), UiText.Get("读取输入状态"),
            UiText.Get("读取输入序列进度、按键、窗口与当前视口的逻辑像素范围。"), []),
        new("ui.input.cancel", UiText.Get("界面"), UiText.Get("停止模拟输入"),
            UiText.Get("取消未执行的步骤并释放虚拟按键，已经完成的编辑仍然保留。"),
            [Param("sequenceId", "integer", false, UiText.Get("指定序列号可避免误停其他序列"))]),
        new("ui.input.files", UiText.Get("界面"), UiText.Get("无窗口文件选择队列"),
            UiText.Get("为无窗口 CLI 预先提供打开、保存和文件夹路径，界面操作按顺序消费。仅在 --headless 编辑器中有效。"),
            [Param("choices", "object[]", false, "Replace with 0..64 choices: {kind: open/save/folder, path: absolute path, title: optional exact title}. Omit to inspect; [] clears. Save never accepts an existing target.")])
    ];

    private readonly record struct InputPoint(string Space, Vector2 Position, InputControl? Control = null);
    private sealed record InputFrame(int Step, InputPoint? Point, int Buttons, ImGuiKey[] Keys, Vector2 Wheel, string? Text,
        bool Inspect = false, bool VerifyHover = false);
    private const int MaxInputFrames = 16_384;
    private readonly Queue<InputFrame> _inputFrames = new();
    private long _inputSequence;
    private int _failedChoicesAtStart;
    private int _inputCompleted, _inputTotal, _inputStepCount, _inputStep = -1;
    private string _inputPhase = "idle";
    private string? _inputReason;
    private bool _injectingEditorInput, _inputCancel, _inputWantText, _inputActive, _inputHovered;
    private long _inputDeadline;
    private Vector2 _inputMouse;
    private ImGuiKey[] _inputKeys = [];
    private int _inputButtons;
    private (string Name, Vector2 Origin, Vector2 Size)? _inputViewport;
    private bool EditorInputFocused => IsFocused || _injectingEditorInput;

    private void RecordInputViewport(string name, Vector2 origin, Vector2 size)
    {
        if (size.X > 0 && size.Y > 0) _inputViewport = (name, origin, size);
    }

    private object ExecuteInputCommand(string id, JsonElement args) => RunOnUi(() =>
    {
        const string subject = "ui.input";
        switch (id)
        {
            case "ui.input.status":
                RequireAutomationArguments(args, subject, "commandId");
                break;
            case "ui.input.cancel":
                RequireAutomationArguments(args, subject, "commandId", "sequenceId");
                if (args.TryGetProperty("sequenceId", out var target) &&
                    (target.ValueKind != JsonValueKind.Number || !target.TryGetInt64(out var value) || value != _inputSequence))
                    throw new ArgumentException(UiText.Get("输入序列号不匹配"));
                if (_inputFrames.Count != 0) CancelInput("cancelled");
                break;
            case "ui.input.files":
                RequireAutomationArguments(args, subject, "commandId", "choices");
                if (!EditorApplication.Headless)
                    throw new InvalidOperationException(UiText.Get("无窗口文件选择队列仅可在 headless 模式使用"));
                if (!args.TryGetProperty("choices", out var choices))
                    return NativeDialogs.FileChoices();
                if (_inputFrames.Count != 0) throw new InvalidOperationException(UiText.Get("已有输入序列正在执行"));
                if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() > 64)
                    throw new ArgumentException("choices: 0..64");
                var parsed = new List<NativeDialogs.Choice>();
                foreach (var choice in choices.EnumerateArray())
                {
                    RequireAutomationArguments(choice, "choice", "kind", "path", "title");
                    var kind = ReadString(choice, "kind");
                    if (kind is not ("open" or "save" or "folder"))
                        throw new ArgumentException("choice.kind: open / save / folder");
                    var path = ReadString(choice, "path");
                    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                        throw new ArgumentException("choice.path: absolute path required");
                    var title = ReadString(choice, "title");
                    if (choice.TryGetProperty("title", out _) && string.IsNullOrWhiteSpace(title))
                        throw new ArgumentException("choice.title: expected a non-empty string");
                    parsed.Add(new NativeDialogs.Choice(kind, Path.GetFullPath(path), title));
                }
                return NativeDialogs.FileChoices(parsed);
            case "ui.input":
                RequireAutomationArguments(args, subject, "commandId", "space", "steps");
                if (_inputFrames.Count != 0) throw new InvalidOperationException(UiText.Get("已有输入序列正在执行"));
                if (InputBlockReason() is { } reason)
                    throw new InvalidOperationException(UiText.Get("当前无法模拟输入") + " (" + reason + ")");
                if (!args.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() is < 1 or > 1024)
                    throw new ArgumentException("steps: 1..1024");
                // 先校验并展开完整序列，再一次性入队。命令线程不等待后续渲染帧。
                var plan = BuildInputPlan(steps, ReadInputSpace(args, "window"));
                foreach (var frame in plan)
                    if (frame.Point is { } point && (point.Position.X >= ClientSize.X || point.Position.Y >= ClientSize.Y))
                        throw new ArgumentException($"steps[{frame.Step}]: pointOutsideWindow");
                foreach (var frame in plan) _inputFrames.Enqueue(frame);
                _inputSequence++;
                _failedChoicesAtStart = NativeDialogs.FailedChoices;
                _inputCompleted = 0;
                _inputTotal = plan.Count;
                _inputStepCount = steps.GetArrayLength();
                _inputStep = -1;
                _inputReason = null;
                _inputPhase = "queued";
                _inputCancel = false;
                _inputDeadline = Environment.TickCount64 + 300_000;
                break;
            default: throw new ArgumentException(id);
        }
        return DescribeInput();
    });

    private object DescribeInput() => new
    {
        sequenceId = _inputSequence, phase = _inputPhase, running = _inputFrames.Count != 0,
        reason = _inputReason, stepIndex = _inputStep, stepCount = _inputStepCount,
        completedFrames = _inputCompleted, frameCount = _inputTotal,
        window = new { width = ClientSize.X, height = ClientSize.Y, focused = IsFocused,
            framebufferWidth = FramebufferSize.X, framebufferHeight = FramebufferSize.Y },
        viewport = _inputViewport is { } view ? new
        {
            name = view.Name, x = view.Origin.X, y = view.Origin.Y, width = view.Size.X, height = view.Size.Y
        } : null,
        pointer = new { x = _inputMouse.X, y = _inputMouse.Y },
        buttons = new[] { "left", "right", "middle", "x1", "x2" }.Where((_, i) => (_inputButtons & (1 << i)) != 0).ToArray(),
        keys = _inputKeys.Select(key => key.ToString()).ToArray(),
        wantsText = _inputWantText, anyItemActive = _inputActive, anyItemHovered = _inputHovered,
        blockedBy = InputBlockReason()
    };

    private static string ReadInputSpace(JsonElement args, string fallback)
    {
        if (!args.TryGetProperty("space", out _)) return fallback;
        var value = ReadString(args, "space")?.ToLowerInvariant();
        return value is "window" or "viewport" or "scene" or "render" ? value :
            throw new ArgumentException("space: window / viewport / scene / render");
    }

    private static ImGuiKey ReadInputKey(string name, bool modifierOnly = false)
    {
        var modifier = name.ToUpperInvariant() switch
        {
            "CTRL" or "CONTROL" or "LEFTCTRL" => ImGuiKey.LeftCtrl, "RIGHTCTRL" => ImGuiKey.RightCtrl,
            "SHIFT" or "LEFTSHIFT" => ImGuiKey.LeftShift, "RIGHTSHIFT" => ImGuiKey.RightShift,
            "ALT" or "LEFTALT" => ImGuiKey.LeftAlt, "RIGHTALT" => ImGuiKey.RightAlt,
            "SUPER" or "LEFTSUPER" => ImGuiKey.LeftSuper, "RIGHTSUPER" => ImGuiKey.RightSuper,
            _ => ImGuiKey.None
        };
        if (modifier != ImGuiKey.None) return modifier;
        if (modifierOnly) throw new ArgumentException("modifiers: Ctrl / Shift / Alt / Super");
        if (ShortcutBindingRouter.TryGetImGuiKey(name, out var key)) return key;
        if (name.All(char.IsAsciiLetterOrDigit) && char.IsAsciiLetter(name.FirstOrDefault()) &&
            Enum.TryParse(name, true, out key) && key is >= ImGuiKey.Tab and <= ImGuiKey.KeypadEqual)
            return key;
        throw new ArgumentException(UiText.Format($"不支持的按键：{name}"));
    }

    private static float InputNumber(JsonElement step, string name, float? fallback = null)
    {
        if (!step.TryGetProperty(name, out _) && fallback.HasValue) return fallback.Value;
        if (ReadNumber(step, name) is { } n && double.IsFinite(n) && Math.Abs(n) <= 1_000_000) return (float)n;
        throw new ArgumentException(UiText.Format($"缺少或无效的数值：{name}"));
    }

    private static List<InputFrame> BuildInputPlan(JsonElement steps, string space)
    {
        var frames = new List<InputFrame>();
        var held = new HashSet<ImGuiKey>();
        var buttons = 0;
        var index = -1;
        InputPoint? point = null;
        foreach (var step in steps.EnumerateArray())
        {
            ++index;
            if (step.ValueKind != JsonValueKind.Object) throw new ArgumentException($"steps[{index}]");
            var type = ReadString(step, "type")?.ToLowerInvariant();
            var localSpace = ReadInputSpace(step, space);
            var temporary = new HashSet<ImGuiKey>();
            if (step.TryGetProperty("modifiers", out var mods))
            {
                if (mods.ValueKind != JsonValueKind.Array) throw new ArgumentException("modifiers: string[]");
                foreach (var mod in mods.EnumerateArray())
                    temporary.Add(ReadInputKey(mod.ValueKind == JsonValueKind.String ? mod.GetString()! : "", true));
            }

            void Add(int repeat = 1, Vector2 wheel = default, string? text = null, bool inspect = false, bool verifyHover = false)
            {
                if (frames.Count + repeat >= MaxInputFrames) throw new ArgumentException(UiText.Get("输入序列过长"));
                var state = new InputFrame(index, point, buttons, held.Union(temporary).ToArray(), wheel, text, inspect, verifyHover);
                for (var i = 0; i < repeat; i++) frames.Add(state);
            }

            int Count(int fallback)
            {
                if (!step.TryGetProperty("frames", out var field)) return fallback;
                if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var n) && n is >= 1 and <= 4096) return n;
                throw new ArgumentException("frames: 1..4096");
            }

            void Fields(params string[] names) => RequireAutomationArguments(step, $"steps[{index}]", ["type", "space", "modifiers", ..names]);
            switch (type)
            {
                case "move":
                case "down":
                case "up":
                case "click":
                case "doubleclick":
                case "drag":
                case "wheel":
                {
                    if (step.TryGetProperty("label", out _))
                    {
                        RequireAutomationArguments(step, $"steps[{index}]", "type", "modifiers", "label", "window", "id", "button");
                        if (type is not ("click" or "doubleclick") || buttons != 0)
                            throw new ArgumentException($"steps[{index}]: label requires click/doubleClick with all buttons released");
                        var control = InputControl.Parse(step);
                        // 上一步可能刚展开菜单。单独采一帧，再移动到新位置并检查实际悬停项。
                        Add(inspect: true);
                        point = new InputPoint("window", default, control);
                        Add(verifyHover: true);
                    }
                    else
                    {
                        if (type == "wheel") Fields("x", "y", "dx", "dy");
                        else if (type == "drag") Fields("x", "y", "toX", "toY", "button", "frames");
                        else if (type == "move") Fields("x", "y");
                        else Fields("x", "y", "button");
                        if (step.TryGetProperty("x", out _) || step.TryGetProperty("y", out _) || type is "move" or "drag")
                        {
                            var start = new Vector2(InputNumber(step, "x"), InputNumber(step, "y"));
                            if (start.X < 0 || start.Y < 0) throw new ArgumentException("x,y >= 0");
                            point = new InputPoint(localSpace, start);
                            if (type != "up") Add();
                        }
                    }
                    if (point is null) throw new ArgumentException(UiText.Get("首次鼠标操作需要 x 和 y"));
                    if (type == "move") break;
                    if (type == "wheel")
                    {
                        var delta = new Vector2(InputNumber(step, "dx", 0), InputNumber(step, "dy", 0));
                        if (delta == Vector2.Zero || Math.Abs(delta.X) > 100 || Math.Abs(delta.Y) > 100)
                            throw new ArgumentException("wheel: 0 < max(|dx|, |dy|) <= 100");
                        Add(wheel: delta);
                        break;
                    }
                    var button = !step.TryGetProperty("button", out _) ? 1 : ReadString(step, "button")?.ToLowerInvariant() switch
                    {
                        "left" => 1, "right" => 2, "middle" => 4, "x1" => 8, "x2" => 16,
                        _ => throw new ArgumentException("button: left / right / middle / x1 / x2")
                    };
                    if (((buttons & button) != 0) != (type == "up")) throw new ArgumentException(UiText.Get("鼠标按下与释放顺序无效"));
                    if (type == "up") { buttons &= ~button; Add(); break; }
                    buttons |= button;
                    Add();
                    if (type == "down") break;
                    if (type == "drag")
                    {
                        var from = point.Value.Position;
                        var to = new Vector2(InputNumber(step, "toX"), InputNumber(step, "toY"));
                        if (to.X < 0 || to.Y < 0) throw new ArgumentException("toX,toY >= 0");
                        var count = Count(12);
                        for (var n = 1; n <= count; ++n)
                        {
                            point = new InputPoint(localSpace, Vector2.Lerp(from, to, n / (float)count));
                            Add();
                        }
                    }
                    buttons &= ~button;
                    Add();
                    if (type == "doubleclick") { buttons |= button; Add(); buttons &= ~button; Add(); }
                    break;
                }
                case "press":
                case "keydown":
                case "keyup":
                {
                    if (type == "press") Fields("key", "frames"); else Fields("key");
                    var raw = ReadString(step, "key") ?? throw new ArgumentException("key");
                    var parts = raw.Split('+', StringSplitOptions.TrimEntries);
                    if (type != "press" && parts.Length != 1) throw new ArgumentException("keyDown/keyUp: single key");
                    foreach (var mod in parts.AsSpan(0, parts.Length - 1)) temporary.Add(ReadInputKey(mod, true));
                    var key = ReadInputKey(parts[^1]);
                    if (type == "keyup" ? !held.Remove(key) : !held.Add(key))
                        throw new ArgumentException(UiText.Get("键盘按下与释放顺序无效"));
                    Add(Count(1));
                    if (type == "press") { held.Remove(key); temporary.Clear(); Add(); }
                    break;
                }
                case "text":
                    Fields("text");
                    var text = ReadString(step, "text");
                    if (string.IsNullOrEmpty(text) || text.Length > 16_384 || text.Contains('\0'))
                        throw new ArgumentException("text: 1..16384");
                    Add(text: text);
                    break;
                case "wait":
                    Fields("frames");
                    Add(Count(1));
                    break;
                default: throw new ArgumentException($"steps[{index}].type: {type}");
            }
        }
        // 即使最后一步是按下，也在下一帧发送释放，绝不跨请求保留按下状态。
        frames.Add(new InputFrame(index, point, 0, [], default, null));
        return frames;
    }

    private string? InputBlockReason()
    {
        if (_controller is null) return "controller";
        if (_welcomeWindow?.IsOpen == true) return "welcome";
        if (_projectOperation.IsRunning) return "projectOperation";
        if (_sceneMouseCaptured || _freeFlyActive) return "mouseCapture";
        if (_screenColorSampling && !EditorApplication.Headless) return "colorSampler";
        if (ClientSize.X <= 0 || ClientSize.Y <= 0) return "windowSize";
        if (IsFocused && (KeyboardState.IsAnyKeyDown || MouseState.IsAnyButtonDown)) return "physicalInput";
        return null;
    }

    private void CancelInput(string reason)
    {
        _inputPhase = "releasing";
        _inputReason = reason;
        _inputCancel = true;
    }

    private void PrepareInputFrame(VulkanImGuiController controller)
    {
        _injectingEditorInput = _inputFrames.Count != 0;
        controller.FrameInput = _injectingEditorInput ? InjectInputFrame : null;
        if (_injectingEditorInput && !_inputCancel)
        {
            if (InputBlockReason() is { } reason) CancelInput(reason);
            else if (Environment.TickCount64 >= _inputDeadline) CancelInput("timeout");
        }
    }

    // 从上一帧真实绘制的视口取坐标；切换标签或调整布局后不复用已隐藏视口的位置。
    private bool TryInputPoint(InputPoint point, out Vector2 position)
    {
        position = point.Control?.Center ?? point.Position;
        if (point.Space != "window")
        {
            if (_inputViewport is not { } viewport ||
                (point.Space != "viewport" && point.Space != viewport.Name) ||
                position.X >= viewport.Size.X || position.Y >= viewport.Size.Y) return false;
            position += viewport.Origin;
        }
        return position.X >= 0 && position.Y >= 0 && position.X < ClientSize.X && position.Y < ClientSize.Y;
    }

    private void InjectInputFrame(ImGuiIOPtr io)
    {
        var current = _inputFrames.Peek();
        if (!_inputCancel && current.Step != _inputStep)
        {
            _inputStep = current.Step;
            // 在按下前校验完整拖动范围，避免越界终点产生半次拖动。
            foreach (var frame in _inputFrames)
            {
                if (frame.Step != current.Step) break;
                if (frame.Point is not { } candidate || candidate.Control != null || TryInputPoint(candidate, out _)) continue;
                CancelInput("pointOutsideTarget");
                break;
            }
        }
        if (!_inputCancel && current.Inspect) RequestInputInspection();
        if (!_inputCancel && current.VerifyHover && current.Point?.Control is { } target &&
            target.Resolve() is { } error) CancelInput(error);
        if (!_inputCancel && current.Point is { } point)
        {
            if (!TryInputPoint(point, out var position)) CancelInput("pointOutsideTarget");
            else _inputMouse = position;
        }

        io.ClearEventsQueue();
        if (_inputCompleted == 0 || _inputCancel)
        {
            io.ClearInputKeys();
            io.ClearInputMouse();
        }
        if (_inputCancel)
        {
            _inputButtons = 0;
            _inputKeys = [];
            return;
        }

        _inputPhase = "running";
        io.AddFocusEvent(true);
        if (current.Point.HasValue) io.AddMousePosEvent(_inputMouse.X, _inputMouse.Y);
        for (var i = 0; i < 5; i++)
            io.AddMouseButtonEvent(i, (current.Buttons & (1 << i)) != 0);
        if (current.Wheel != Vector2.Zero) io.AddMouseWheelEvent(current.Wheel.X, current.Wheel.Y);
        foreach (var previous in _inputKeys)
            if (!current.Keys.Contains(previous)) io.AddKeyEvent(previous, false);
        foreach (var key in current.Keys) io.AddKeyEvent(key, true);
        _inputKeys = current.Keys;
        _inputButtons = current.Buttons;
        void Mod(ImGuiKey mod, ImGuiKey left, ImGuiKey right) =>
            io.AddKeyEvent(mod, _inputKeys.Contains(left) || _inputKeys.Contains(right));
        Mod(ImGuiKey.ModCtrl, ImGuiKey.LeftCtrl, ImGuiKey.RightCtrl);
        Mod(ImGuiKey.ModAlt, ImGuiKey.LeftAlt, ImGuiKey.RightAlt);
        Mod(ImGuiKey.ModShift, ImGuiKey.LeftShift, ImGuiKey.RightShift);
        Mod(ImGuiKey.ModSuper, ImGuiKey.LeftSuper, ImGuiKey.RightSuper);
        if (current.Text is { } text)
            foreach (var rune in text.EnumerateRunes()) io.AddInputCharacter((uint)rune.Value);
    }

    private void CompleteInputFrame()
    {
        var io = ImGui.GetIO();
        _inputWantText = io.WantTextInput;
        _inputActive = ImGui.IsAnyItemActive();
        _inputHovered = ImGui.IsAnyItemHovered();
        if (!_injectingEditorInput) return;
        if (!_inputCancel && NativeDialogs.FailedChoices != _failedChoicesAtStart)
            CancelInput("fileDialog: " + NativeDialogs.LastFailure);
        if (!_inputCancel && _inputFrames.Peek() is { VerifyHover: true, Point: { Control: { } target } } &&
            (!_inputHovered || HoveredControlId() != target.Id)) CancelInput("controlNotHovered");
        if (_inputCancel)
        {
            // 文件选择或控件命中检查会在绘制结束时取消，此时当前帧已注入按键。
            // 无窗口模式下一帧不会再收到物理按键释放事件。
            if (EditorApplication.Headless)
            {
                io.ClearInputKeys();
                io.ClearInputMouse();
                _inputKeys = [];
                _inputButtons = 0;
            }
            _inputFrames.Clear();
            _inputPhase = "cancelled";
        }
        else
        {
            _inputFrames.Dequeue();
            ++_inputCompleted;
            if (_inputFrames.Count == 0) _inputPhase = "completed";
        }
        _injectingEditorInput = false;
    }
}
