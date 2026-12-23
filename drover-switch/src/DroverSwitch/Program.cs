using System;
using DroverSwitch.Services;

namespace DroverSwitch;

/// <summary>Точка входа: браузер запускает DroverSwitch.exe как хост Native Messaging (без WPF и трея),
/// иначе — обычное приложение.</summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (NativeMessaging.IsHostLaunch(args))
            return NativeHost.Run(args);
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
