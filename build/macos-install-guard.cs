using System;
using System.Diagnostics;
using System.Threading;

// 후보 2.0.9 이후 앱과 세션을 넘는 mutex를 공유한다. 이전 버전은 설치기의 PID 검사로 보호한다.
internal static class MacInstallGuard
{
    static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOS() || args.Length < 1)
            return 2;
        using Mutex mutex = new Mutex(false, @"Global\PickCanvas.CrossPlatform.Main");
        bool held;
        try
        {
            held = mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            held = true;
        }
        if (!held)
        {
            Console.Error.WriteLine("실행 중인 공통 앱이 있어 설치를 차단했습니다.");
            return 23;
        }
        Console.WriteLine("설치 잠금을 확보했습니다.");
        try
        {
            ProcessStartInfo info = new ProcessStartInfo(args[0]) { UseShellExecute = false };
            for (int i = 1; i < args.Length; i++)
                info.ArgumentList.Add(args[i]);
            using Process child = Process.Start(info)
                ?? throw new InvalidOperationException("설치 작업을 시작하지 못했습니다.");
            child.WaitForExit();
            return child.ExitCode;
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
