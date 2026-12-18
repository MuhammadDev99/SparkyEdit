namespace SparkyEdit.TimelinePanel.Core.Dev;

public interface ITest
{
    static abstract void Test();
    static abstract void TestPerformance();
    static abstract void TestLogic();
}

public static class Test
{
    public static void RunAll()
    {
        AddClip.Test();
        MoveClip.Test();
        ResizeClip.Test();
        StartupTests.Test();
    }
}
