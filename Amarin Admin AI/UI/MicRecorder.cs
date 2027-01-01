using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows.Threading;
using Amarin.Core;

namespace Amarin.UI;

/// <summary>
/// Запись с микрофона по умолчанию (D14) — waveIn из winmm, 16 кГц, 16 бит, моно. Без пакетов:
/// NAudio ради одной записи раздул бы программу.
/// </summary>
/// <remarks>
/// Буферы опрашиваются таймером диспетчера по флагу WHDR_DONE, а не обратным вызовом драйвера:
/// тот приходит на чужом потоке, и из него нельзя звать сам waveIn — легко получить взаимную
/// блокировку. Буферы и заголовки лежат в неуправляемой памяти: драйвер пишет в них, пока
/// сборщик мусора двигал бы управляемые массивы.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class MicRecorder : IDisposable
{
    private const int BufferCount = 6;
    private const int BufferBytes = WavFile.BytesPerSecond / 10;
    private const uint WhdrDone = 1;
    private const uint CallbackNull = 0;
    private static readonly UIntPtr WaveMapper = new(0xFFFFFFFF);

    private readonly List<(IntPtr Header, IntPtr Data)> _buffers = [];
    private readonly MemoryStream _pcm = new();
    private int _recordedBytes;
    // Normal, а не Background по умолчанию: анимация точек громкости каждый кадр занимает очередь
    // отрисовкой, и фоновый опрос срабатывал раз в ~125 мс при кусках по 100 мс. Куски копились
    // и приходили парами, индикатор замирал, а при лишней нагрузке окна звук терялся.
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(40) };
    private IntPtr _device;
    private bool _stopped;
    private int _nextBuffer;

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveInOpen(out IntPtr device, UIntPtr deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);

    [DllImport("winmm.dll")]
    private static extern uint waveInPrepareHeader(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInUnprepareHeader(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInAddBuffer(IntPtr device, IntPtr header, uint size);

    [DllImport("winmm.dll")]
    private static extern uint waveInStart(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern uint waveInStop(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern uint waveInReset(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern uint waveInClose(IntPtr device);

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();

    /// <summary>Записан очередной кусок (~100 мс) — для индикатора громкости у кнопки.</summary>
    public event Action<byte[]>? ChunkRecorded;

    public event Action? LimitReached;

    public TimeSpan Elapsed => WavFile.Duration(_recordedBytes);

    /// <summary>В режиме WebSocket куски сразу уходят распознавателю, собирать второй экземпляр записи незачем.</summary>
    public bool StreamOnly { get; init; }

    /// <summary>Открывает микрофон. False — микрофона нет или доступ к нему закрыт.</summary>
    public bool Start()
    {
        var format = new WaveFormat
        {
            FormatTag = 1,
            Channels = 1,
            SamplesPerSec = WavFile.SampleRate,
            AvgBytesPerSec = WavFile.BytesPerSecond,
            BlockAlign = 2,
            BitsPerSample = 16
        };
        if (waveInOpen(out _device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, CallbackNull) != 0)
        {
            _device = IntPtr.Zero;
            return false;
        }

        for (var i = 0; i < BufferCount; i++)
        {
            var data = Marshal.AllocHGlobal(BufferBytes);
            var header = Marshal.AllocHGlobal((int)HeaderSize);
            Marshal.StructureToPtr(new WaveHeader { Data = data, BufferLength = BufferBytes }, header, false);
            _buffers.Add((header, data));
            _ = waveInPrepareHeader(_device, header, HeaderSize);
            _ = waveInAddBuffer(_device, header, HeaderSize);
        }

        if (waveInStart(_device) != 0)
        {
            Release();
            return false;
        }

        _poll.Tick += (_, _) => Collect(requeue: true);
        _poll.Start();
        return true;
    }

    /// <summary>Готовые буферы — в запись; снова в очередь драйвера, пока пишем.</summary>
    private void Collect(bool requeue)
    {
        for (var checkedBuffers = 0; checkedBuffers < _buffers.Count; checkedBuffers++)
        {
            // После оборота очереди младшие индексы содержат более поздний звук.
            var (header, data) = _buffers[_nextBuffer];
            var state = Marshal.PtrToStructure<WaveHeader>(header);
            if ((state.Flags & WhdrDone) == 0)
            {
                break;
            }

            _nextBuffer = (_nextBuffer + 1) % _buffers.Count;

            if (state.BytesRecorded > 0)
            {
                var chunk = new byte[state.BytesRecorded];
                Marshal.Copy(data, chunk, 0, chunk.Length);
                _recordedBytes += chunk.Length;
                if (!StreamOnly)
                {
                    _pcm.Write(chunk);
                }

                ChunkRecorded?.Invoke(chunk);
            }

            if (requeue && !_stopped)
            {
                // Флаг «готово» снимается повторной подготовкой — так требует waveIn.
                _ = waveInUnprepareHeader(_device, header, HeaderSize);
                Marshal.StructureToPtr(new WaveHeader { Data = data, BufferLength = BufferBytes }, header, false);
                _ = waveInPrepareHeader(_device, header, HeaderSize);
                _ = waveInAddBuffer(_device, header, HeaderSize);
            }
        }

        if (requeue && Elapsed >= WavFile.MaxLength)
        {
            LimitReached?.Invoke();
        }
    }

    /// <summary>Останавливает запись и отдаёт WAV. Пустой — ничего не записалось.</summary>
    public byte[] Stop()
    {
        if (_device == IntPtr.Zero)
        {
            return [];
        }

        _stopped = true;
        _poll.Stop();
        _ = waveInStop(_device);
        _ = waveInReset(_device);
        Collect(requeue: false);
        Release();
        return _pcm.Length == 0 ? [] : WavFile.Build(_pcm.GetBuffer().AsSpan(0, (int)_pcm.Length));
    }

    private void Release()
    {
        if (_device != IntPtr.Zero)
        {
            foreach (var (header, _) in _buffers)
            {
                _ = waveInUnprepareHeader(_device, header, HeaderSize);
            }

            _ = waveInClose(_device);
            _device = IntPtr.Zero;
        }

        foreach (var (header, data) in _buffers)
        {
            Marshal.FreeHGlobal(header);
            Marshal.FreeHGlobal(data);
        }

        _buffers.Clear();
    }

    public void Dispose()
    {
        _stopped = true;
        _poll.Stop();
        if (_device != IntPtr.Zero)
        {
            _ = waveInStop(_device);
            _ = waveInReset(_device);
        }

        Release();
        _pcm.Dispose();
    }
}
