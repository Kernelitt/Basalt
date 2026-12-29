// src/Basalt.Core/Logging/Logs.cs
using Brutal.Logging;

namespace Basalt;

public static class Logs
{
    public static readonly LogCategory Engine = LogCategory.Make("Basalt");
    public static readonly LogCategory Window = LogCategory.Make("Basalt.Window");
    public static readonly LogCategory Input = LogCategory.Make("Basalt.Input");
    public static readonly LogCategory Render = LogCategory.Make("Basalt.Render");
    public static readonly LogCategory Audio = LogCategory.Make("Basalt.Audio");
    public static readonly LogCategory Assets = LogCategory.Make("Basalt.Assets");
    public static readonly LogCategory Net = LogCategory.Make("Basalt.Net");
}