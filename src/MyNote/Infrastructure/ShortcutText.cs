namespace MyNote.Infrastructure;

public static class ShortcutText
{
    public static bool IsMacOS => OperatingSystem.IsMacOS();
    public static string PrimaryPrefix => IsMacOS ? "Cmd" : "Ctrl";
    public static string Save => PrimaryPrefix + "+S";
    public static string Preview => PrimaryPrefix + "+E";
    public static string Sidebar => PrimaryPrefix + "+B";
    public static string Undo => PrimaryPrefix + "+Z";
    public static string Redo => IsMacOS ? "Cmd+Shift+Z" : "Ctrl+Y";
    public static string PlainPaste => PrimaryPrefix + "+Shift+V";
    public static string Quit => PrimaryPrefix + "+Q";
}
