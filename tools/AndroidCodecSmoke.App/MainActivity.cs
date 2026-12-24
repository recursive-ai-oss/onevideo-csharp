using System.Text;
using Android.App;
using Android.OS;
using Android.Util;

namespace AndroidCodecSmoke;

[Activity(Name = "ai.recursive.onevideo.codecsmoke.MainActivity", Exported = true, MainLauncher = true)]
public sealed class MainActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        string files = GetExternalFilesDir(null)!.AbsolutePath;
        string[] args = (Intent?.GetStringExtra("args") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < args.Length; i++)
        {
            args[i] = Path.Combine(files, args[i]);
        }

        new Thread(() =>
        {
            Console.SetOut(new LogWriter());
            try
            {
                Log.Info("SMOKE", $"DONE {Smoke.Main(args)}");
            }
            catch (Exception e)
            {
                Log.Info("SMOKE", $"DONE crashed: {e}");
            }
        }).Start();
    }

    private sealed class LogWriter : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value) => Log.Info("SMOKE", value ?? "");
    }
}
