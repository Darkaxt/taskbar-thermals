using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace TaskbarThermals;

/// <summary>One sampler thread; disposal independently cancels its exact owned native process.</summary>
internal sealed class SensorProcess : IDisposable
{
    private readonly object _ownership = new();
    private readonly ProcessStartInfo _start;
    private Session? _session;
    private bool _disposed;
    private string _cpuName = "?", _gpuName = "?";

    internal SensorProcess(string? runtimeDirectory) : this(CreateStartInfo(runtimeDirectory)) { }
    internal SensorProcess(ProcessStartInfo start) { _start = start; }

    public string CpuName => Volatile.Read(ref _cpuName);
    public string GpuName => Volatile.Read(ref _gpuName);
    internal int? WorkerProcessId { get { lock (_ownership) return _session?.ProcessId; } }

    private static ProcessStartInfo CreateStartInfo(string? runtimeDirectory)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Missing application image."))
        {
            WorkingDirectory = AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("--sensor-worker");
        if (runtimeDirectory != null)
        {
            start.ArgumentList.Add("--runtime-directory");
            start.ArgumentList.Add(runtimeDirectory);
        }
        return start;
    }

    public Reading Read()
    {
        Session session;
        lock (_ownership)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            session = _session ??= new Session(_start);
        }
        try
        {
            SensorSample sample = session.Read();
            Volatile.Write(ref _cpuName, sample.CpuName);
            Volatile.Write(ref _gpuName, sample.GpuName);
            return sample.Reading;
        }
        catch
        {
            lock (_ownership)
                if (ReferenceEquals(_session, session)) _session = null;
            session.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        Session? session;
        lock (_ownership)
        {
            if (_disposed) return;
            _disposed = true;
            session = _session;
            _session = null;
        }
        session?.Dispose();
    }

    private sealed class Session : IDisposable
    {
        private readonly Process _process;
        private readonly SafeFileHandle _job;
        private readonly Task _stderrDrain;
        private bool _hello;
        private int _disposed;
        internal int ProcessId => _process.Id;

        internal Session(ProcessStartInfo start)
        {
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WindowStyle = ProcessWindowStyle.Hidden;
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.StandardInputEncoding = start.StandardOutputEncoding = start.StandardErrorEncoding = new UTF8Encoding(false);
            _job = NativeJob.Create();
            _process = new Process { StartInfo = start };
            bool started = false;
            try
            {
                started = _process.Start();
                if (!started) throw new InvalidOperationException("Sensor process did not start.");
                if (!NativeJob.AssignProcessToJobObject(_job, _process.SafeHandle)) throw new Win32Exception(Marshal.GetLastWin32Error());
                // Drain native diagnostics without an unbounded retained log or a
                // full stderr pipe blocking the only hardware reader.
                _stderrDrain = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            }
            catch
            {
                _job.Dispose();
                if (started)
                {
                    try { if (!_process.HasExited) _process.Kill(); }
                    catch (InvalidOperationException) when (_process.HasExited) { }
                    _process.WaitForExit();
                }
                _process.Dispose();
                throw;
            }
        }

        internal SensorSample Read()
        {
            if (!_hello)
            {
                _process.StandardInput.WriteLine("hello");
                _process.StandardInput.Flush();
                if (Response().Kind != "hello") throw new InvalidDataException("Invalid sensor handshake.");
                _hello = true;
            }
            _process.StandardInput.WriteLine("sample");
            _process.StandardInput.Flush();
            var response = Response();
            if (response.Kind != "sample" || response.Sample is null) throw new InvalidDataException("Sensor response has no sample.");
            return response.Sample;
        }

        private SensorEnvelope Response()
        {
            string? line = _process.StandardOutput.ReadLine();
            if (line is null) throw new IOException("Sensor worker closed its output stream.");
            var response = JsonSerializer.Deserialize<SensorEnvelope>(line, SensorWorker.Json);
            if (response is null || response.Protocol != SensorWorker.Protocol) throw new InvalidDataException("Sensor protocol mismatch.");
            if (response.Error != null) throw new IOException("Sensor worker: " + response.Error);
            return response;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // Closing the owner's non-inherited job handle cancels the exact
            // child even if it is stuck inside a native sensor call. No deadline
            // or process-name kill is involved; join the actual terminal state.
            _job.Dispose();
            try
            {
                _process.WaitForExit();
                _stderrDrain.GetAwaiter().GetResult();
            }
            finally { _process.Dispose(); }
        }
    }

    private static class NativeJob
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            internal long ProcessTime, JobTime;
            internal uint Flags;
            internal UIntPtr MinimumWorkingSet, MaximumWorkingSet;
            internal uint ActiveProcessLimit;
            internal UIntPtr Affinity;
            internal uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { internal ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            internal BasicLimits Basic;
            internal IoCounters Io;
            internal UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

        internal static SafeFileHandle Create()
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
            {
                int error = Marshal.GetLastWin32Error();
                job.Dispose();
                throw new Win32Exception(error);
            }
            return job;
        }
    }
}
