namespace SpaceSweeper.App.Diagnostics;

/// <summary>Текущая фаза работы приложения. Нужна, чтобы сторожевой таймер назвал виновника.</summary>
public static class PhaseTracker
{
    private static string _current = "старт";

    public static string Current => Volatile.Read(ref _current);

    public static void Set(string phase) => Volatile.Write(ref _current, phase);

    public static void Clear() => Volatile.Write(ref _current, "ожидание");
}
