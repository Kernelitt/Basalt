// src/Basalt.Core/Input/InputState.cs
using System.Text;
using Brutal.GlfwApi;
using Brutal.Numerics;

namespace Basalt.Input;

public sealed class InputState
{
    private const int KeyCount = 349;   // GLFW_KEY_LAST + 1
    private const int MouseCount = 8;   // GLFW_MOUSE_BUTTON_LAST + 1

    private readonly bool[] _keys = new bool[KeyCount];
    private readonly bool[] _prevKeys = new bool[KeyCount];
    private readonly bool[] _mouse = new bool[MouseCount];
    private readonly bool[] _prevMouse = new bool[MouseCount];
    private readonly StringBuilder _text = new();
    private string? _textCache;
    private double2 _prevMousePos;

    public double2 MousePos { get; private set; }
    public double2 MouseDelta => new(MousePos.X - _prevMousePos.X, MousePos.Y - _prevMousePos.Y);
    public double2 Scroll { get; private set; }
    public GlfwModifier Mods { get; private set; }

    public string TextInput => _textCache ??= _text.Length == 0 ? string.Empty : _text.ToString();

    internal InputState(GlfwWindow window)
    {
        window.OnKey += (_, key, _, action, mods) =>
        {
            int i = (int)key;
            if ((uint)i >= KeyCount) return;
            if (action == GlfwKeyAction.Press) _keys[i] = true;
            else if (action == GlfwKeyAction.Release) _keys[i] = false;
            Mods = mods;
        };
        window.OnMouseButton += (_, button, action, mods) =>
        {
            int i = (int)button;
            if ((uint)i >= MouseCount) return;
            if (action == GlfwButtonAction.Press) _mouse[i] = true;
            else if (action == GlfwButtonAction.Release) _mouse[i] = false;
            Mods = mods;
        };
        window.OnCursorPos += (_, pos) => MousePos = pos;
        window.OnScroll += (_, offset) => Scroll = new double2(Scroll.X + offset.X, Scroll.Y + offset.Y);
        window.OnChar += (_, codepoint) =>
        {
            if (codepoint <= 0xFFFF) _text.Append((char)codepoint);
            else _text.Append(char.ConvertFromUtf32((int)codepoint));
        };
    }

    internal void BeginFrame()
    {
        Array.Copy(_keys, _prevKeys, KeyCount);
        Array.Copy(_mouse, _prevMouse, MouseCount);
        _prevMousePos = MousePos;
        Scroll = default;
        _text.Clear();
        _textCache = null;
    }

    public bool IsKeyDown(GlfwKey key) { int i = (int)key; return (uint)i < KeyCount && _keys[i]; }
    public bool WasKeyPressed(GlfwKey key) { int i = (int)key; return (uint)i < KeyCount && _keys[i] && !_prevKeys[i]; }
    public bool WasKeyReleased(GlfwKey key) { int i = (int)key; return (uint)i < KeyCount && !_keys[i] && _prevKeys[i]; }

    public bool IsMouseDown(GlfwMouseButton b) { int i = (int)b; return (uint)i < MouseCount && _mouse[i]; }
    public bool WasMousePressed(GlfwMouseButton b) { int i = (int)b; return (uint)i < MouseCount && _mouse[i] && !_prevMouse[i]; }

    public bool Control => IsKeyDown(GlfwKey.LeftControl) || IsKeyDown(GlfwKey.RightControl);
    public bool Shift => IsKeyDown(GlfwKey.LeftShift) || IsKeyDown(GlfwKey.RightShift);
    public bool Alt => IsKeyDown(GlfwKey.LeftAlt) || IsKeyDown(GlfwKey.RightAlt);
}