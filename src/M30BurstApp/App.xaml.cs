using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace M30BurstApp;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var win = new MainWindow();
        MainWindow = win;
        win.Show();

        // 自检：M30BurstApp.exe --selftest --seconds=4 --shot=<png>
        // 用模拟数据跑完整链路（开始 → 连续采集 → 爆破判定 → 停止保存 → 截图）
        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            var seconds = 4.0;
            var secArg = e.Args.FirstOrDefault(a => a.StartsWith("--seconds=", StringComparison.OrdinalIgnoreCase));
            if (secArg is not null)
                double.TryParse(secArg["--seconds=".Length..], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out seconds);

            var shotArg = e.Args.FirstOrDefault(a => a.StartsWith("--shot=", StringComparison.OrdinalIgnoreCase));
            var shotPath = shotArg is not null
                ? shotArg["--shot=".Length..].Trim('"')
                : Path.Combine(BurstPaths.BaseDir, "shot-burst-app.png");

            // --real：自检不切模拟，走真实设备打开路径（用于验证连不上时的报错）
            var real = e.Args.Any(a => a.Equals("--real", StringComparison.OrdinalIgnoreCase));
            RunSelfTest(win, seconds, shotPath, real);
        }

        // 测速钩子：M30BurstApp.exe --bench（按 Burst.ini 的当前设备参数测压力表 + 34461 最大采集频率，
        // 结果写 bench-result.txt 后退出）
        if (e.Args.Any(a => a.Equals("--bench", StringComparison.OrdinalIgnoreCase)))
        {
            RunBench(win);
        }
    }

    private async void RunBench(MainWindow win)
    {
        var resultPath = Path.Combine(BurstPaths.BaseDir, "bench-result.txt");
        try
        {
            var vm = win.ViewModel;
            vm.Simulate = false;
            await System.Threading.Tasks.Task.Delay(400);
            vm.BenchmarkCommand.Execute(null);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 25000)
            {
                await System.Threading.Tasks.Task.Delay(200);
                vm.RefreshUi();
                if (vm.LogText.Contains("最大采集频率") || vm.LogText.Contains("测速失败"))
                {
                    // 两个设备都测完再收尾
                    if (vm.LogText.Contains("34461 测速失败") || vm.LogText.Contains("34461 最大采集频率"))
                        break;
                }
            }
            await System.Threading.Tasks.Task.Delay(300);
            vm.RefreshUi();
            File.WriteAllText(resultPath, vm.LogText);
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(resultPath, "ERROR: " + ex); } catch { }
        }
        finally
        {
            Shutdown();
        }
    }

    private async void RunSelfTest(MainWindow win, double seconds, string shotPath, bool real)
    {
        var resultPath = Path.Combine(BurstPaths.BaseDir, "selftest-result.txt");
        try
        {
            var vm = win.ViewModel;
            vm.SerialNo = "SELFTEST";
            vm.Simulate = !real;
            vm.SampleHzText = "10";
            vm.DropPercentText = "30";
            await System.Threading.Tasks.Task.Delay(600);

            vm.StartCommand.Execute(null);
            await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(Math.Max(1, seconds)));

            if (vm.IsRunning) vm.StopCommand.Execute(null);

            // 等停止 + 自动保存完成
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 8000 && vm.IsRunning)
                await System.Threading.Tasks.Task.Delay(100);
            await System.Threading.Tasks.Task.Delay(800);

            vm.RefreshUi();
            win.UpdateLayout();
            SavePng(win, shotPath);

            File.WriteAllText(resultPath,
                $"samples={vm.SampleCount}\n" +
                $"maxP={vm.MaxPressureText}\n" +
                $"maxU={vm.MaxOutputText}\n" +
                $"burst={vm.BurstText}\n" +
                $"saved={vm.SavedText}\n" +
                $"shot={shotPath}\n");
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(resultPath, "ERROR: " + ex); } catch { }
        }
        finally
        {
            Shutdown();
        }
    }

    private static void SavePng(Window win, string path)
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(win);
            var bmp = new RenderTargetBitmap(
                (int)Math.Max(1, win.ActualWidth * dpi.DpiScaleX),
                (int)Math.Max(1, win.ActualHeight * dpi.DpiScaleY),
                96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            bmp.Render(win);

            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using var fs = File.Create(path);
            enc.Save(fs);
        }
        catch
        {
            // 截图失败不影响自检结果文件
        }
    }
}
