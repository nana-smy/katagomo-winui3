using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace KataGomoWinUI;

/// <summary>最小 GTP 会话：启一个 KataGo OpenCL 进程，按行收发，单条命令串行。</summary>
public class GtpEngine
{
    private Process? _proc;
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public string Note { get; private set; } = "";
    public event Action<string>? NoteChanged;

    public bool Running => _proc is { HasExited: false };

    private void SetNote(string s)
    {
        Note = s;
        NoteChanged?.Invoke(s);
    }

    public static string KataGomoDir => Path.Combine(AppContext.BaseDirectory, "katagomo");

    public async Task StartAsync(int size, RuleKind rule)
    {
        Stop();
        var dir = KataGomoDir;
        var exe = Path.Combine(dir, "engine", size <= 15 ? "gom15x_opencl.exe" : "gom20x_opencl.exe");
        var cfg = Path.Combine(dir, "engine.cfg");
        var weight = Path.Combine(dir, "weights", "tworule_20x_b18.bin.gz");

        if (!File.Exists(exe))
        {
            SetNote("找不到引擎：" + exe + "\n把 Go 版包里的 katagomo 目录整个拷到程序旁边即可。");
            return;
        }

        var ruleName = rule switch
        {
            RuleKind.Standard => "STANDARD",
            RuleKind.Renju => "RENJU",
            _ => "FREESTYLE",
        };

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = $"gtp -config \"{cfg}\" -model \"{weight}\" -override-config basicRule={ruleName},numSearchThreads={Math.Max(1, Environment.ProcessorCount - 1)}",
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        _proc = new Process { StartInfo = psi };
        _proc.OutputDataReceived += (_, e) => { if (e.Data != null) _lines.Enqueue(e.Data); };
        _proc.ErrorDataReceived += (_, e) => { if (e.Data != null) _lines.Enqueue(e.Data); };

        try
        {
            _proc.Start();
        }
        catch (Exception ex)
        {
            SetNote("引擎启动失败：" + ex.Message);
            _proc = null;
            return;
        }

        _proc.BeginOutputReadLine();
        _proc.BeginErrorReadLine();
        SetNote("引擎启动中：首次 OpenCL 调优 1-3 分钟（只做一次），这段时间不发命令…");

        var name = await CmdAsync("name", 360_000);
        if (name.StartsWith("?"))
        {
            SetNote("引擎没有应答（" + name + "），看 katagomo/engine 目录是否完整。");
            return;
        }
        SetNote("引擎就绪：" + name);
    }

    public async Task<string> CmdAsync(string cmd, int timeoutMs = 60_000)
    {
        if (_proc == null) return "? engine not started";
        while (_lines.TryDequeue(out _)) { }

        await _gate.WaitAsync();
        try
        {
            await _proc.StandardInput.WriteLineAsync(cmd);
            await _proc.StandardInput.FlushAsync();

            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                while (_lines.TryDequeue(out var line))
                {
                    var t = line.Trim();
                    if (t.StartsWith("=")) return t.TrimStart('=', ' ').Trim();
                    if (t.StartsWith("?")) return "? " + t.TrimStart('?', ' ').Trim();
                }
                if (_proc.HasExited) return "? engine exited";
                await Task.Delay(40);
            }
            return "? timeout";
        }
        catch (Exception ex)
        {
            return "? " + ex.Message;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task NewGameAsync(int size, RuleKind rule)
    {
        await CmdAsync($"boardsize {size}");
        await CmdAsync("clear_board");
        SetNote($"新局：{size} 路 · {rule}");
    }

    public void Stop()
    {
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.StandardInput.WriteLine("quit");
                _proc.StandardInput.Flush();
                if (!_proc.WaitForExit(3000)) _proc.Kill();
            }
        }
        catch { }
        finally
        {
            _proc?.Dispose();
            _proc = null;
        }
    }
}
