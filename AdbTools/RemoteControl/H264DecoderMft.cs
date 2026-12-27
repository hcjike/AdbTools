using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace AdbTools.RemoteControl
{
    /// <summary>
    /// 使用 Windows 自带 H.264 解码器 MFT 解码（不依赖第三方库）。
    /// 输入为 Annex-B 访问单元，内部转换为 AVCC(length-prefixed) 后送入 MFT，输出 NV12 帧。
    /// </summary>
    internal sealed class H264DecoderMft : IDisposable
    {
        private readonly IMFTransform _transform;
        private byte[] _sequenceHeader;
        private bool _configured;
        private int _width;
        private int _height;
        // 有效画面区域：解码输出可能按 16 对齐补边，只有开孔（aperture）内的像素是真实画面，
        // 补边区域未被写入会显示成绿色条，因此需要按开孔裁剪。
        private int _cropX;
        private int _cropY;
        private int _visibleWidth;
        private int _visibleHeight;
        private long _sampleTime;
        private bool _disposed;
        private int _diagInput;
        private int _diagOutput;

        /// <summary>复用的输出样本与缓冲（尺寸变化时重建），避免每帧申请大块内存。</summary>
        private IMFSample _outSample;
        private IMFMediaBuffer _outBuffer;
        private int _outBufferSize;

        /// <summary>输出 MFT 诊断日志（定位解码问题时使用）。</summary>
        public bool Verbose { get; set; }

        /// <summary>样本直接使用 Annex-B（带起始码，实测系统解码器接受此格式，默认启用）。</summary>
        public bool UseAnnexB { get; set; } = true;

        /// <summary>诊断日志输出（为空时写控制台）。</summary>
        public Action<string> LogSink { get; set; }

        private void Trace(string message)
        {
            Action<string> sink = LogSink;
            if (sink != null) sink(message);
            else Console.WriteLine(message);
        }

        /// <summary>
        /// 解码出一帧：NV12 数据指针、长度、源宽、源高、裁剪起点 X/Y、可见宽高。
        /// 指针仅在回调期间有效；源缓冲按源宽为行距，可见区域从 (cropX, cropY) 开始。
        /// </summary>
        public event Action<IntPtr, int, int, int, int, int, int, int> FrameDecoded;

        public int Width { get { return _width; } }
        public int Height { get { return _height; } }
        public int DecodedFrames { get; private set; }
        public int OutputBufferSize { get; private set; }

        public H264DecoderMft()
        {
            _transform = MfInterop.CreateH264Decoder();
        }

        /// <summary>送入一个访问单元，返回本次解出的帧数。</summary>
        public int Feed(byte[] annexB, bool keyFrame)
        {
            if (_disposed) return 0;
            if (annexB == null || annexB.Length == 0) return 0;

            if (!_configured)
            {
                _sequenceHeader = ExtractParameterSets(annexB, UseAnnexB);
                if (_sequenceHeader == null) return 0; // 还没拿到 SPS/PPS
                ConfigureInputType();
            }

            byte[] avcc = UseAnnexB ? annexB : AnnexBToAvcc(annexB);
            if (avcc.Length == 0) return 0;

            IMFSample sample = CreateSample(avcc);
            int hr = _transform.ProcessInput(0, sample, 0);
            if (Verbose && _diagInput++ < 5)
            {
                Trace("[MFT] ProcessInput hr=0x" + hr.ToString("X8") + " " + L.Get("S0754") + " " + avcc.Length + " " + L.Get("S0755"));
            }
            if (hr == MfInterop.MF_E_NOTACCEPTING)
            {
                // 上一次输入还没取完输出：先取空再重试
                int drained = Drain();
                hr = _transform.ProcessInput(0, sample, 0);
                // ProcessInput 返回后样本由调用方释放（MFT 需要时会自行 AddRef）
                Marshal.ReleaseComObject(sample);
                if (hr < 0) return drained;
                return drained + Drain();
            }

            // 成功路径同样必须释放：否则每帧泄漏一个访问单元的输入缓冲
            Marshal.ReleaseComObject(sample);
            if (hr < 0) return 0;

            return Drain();
        }

        private void ConfigureInputType()
        {
            IMFMediaType inputType;
            MfInterop.Check(MfInterop.MFCreateMediaType(out inputType), L.Get("S0756"));

            Guid major = MfInterop.MFMediaType_Video;
            Guid subtype = MfInterop.MFVideoFormat_H264;
            MfInterop.Check(inputType.SetGUID(ref MfInterop.MF_MT_MAJOR_TYPE, ref major), L.Get("S0757"));
            MfInterop.Check(inputType.SetGUID(ref MfInterop.MF_MT_SUBTYPE, ref subtype), L.Get("S0758"));
            MfInterop.Check(inputType.SetBlob(ref MfInterop.MF_MT_MPEG_SEQUENCE_HEADER, _sequenceHeader, _sequenceHeader.Length), L.Get("S2562"));

            int hr = _transform.SetInputType(0, inputType, 0);
            Marshal.ReleaseComObject(inputType);
            MfInterop.Check(hr, L.Get("S0759"));
            if (Verbose)
            {
                Trace(L.Get("S0760") + " " + _sequenceHeader.Length + " " + L.Get("S0755"));
            }

            _transform.ProcessMessage(MfInterop.MFT_MESSAGE_COMMAND_FLUSH, IntPtr.Zero);
            _transform.ProcessMessage(MfInterop.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, IntPtr.Zero);
            _configured = true;
            ConfigureOutputType();
        }

        private void ConfigureOutputType()
        {
            for (int index = 0; ; index++)
            {
                IMFMediaType type;
                int hr = _transform.GetOutputAvailableType(0, index, out type);
                if (hr < 0) break;

                Guid subtype;
                type.GetGUID(ref MfInterop.MF_MT_SUBTYPE, out subtype);
                if (subtype == MfInterop.MFVideoFormat_NV12)
                {
                    long packed;
                    if (type.GetUINT64(ref MfInterop.MF_MT_FRAME_SIZE, out packed) == 0)
                    {
                        int w, h;
                        MfInterop.UnpackSize(packed, out w, out h);
                        _width = w;
                        _height = h;
                    }

                    int setHr = _transform.SetOutputType(0, type, 0);
                    Marshal.ReleaseComObject(type);
                    MfInterop.Check(setHr, L.Get("S0761"));

                    if (_width <= 0 || _height <= 0)
                    {
                        IMFMediaType current;
                        if (_transform.GetOutputCurrentType(0, out current) == 0)
                        {
                            long packed2;
                            if (current.GetUINT64(ref MfInterop.MF_MT_FRAME_SIZE, out packed2) == 0)
                            {
                                MfInterop.UnpackSize(packed2, out _width, out _height);
                            }
                            Marshal.ReleaseComObject(current);
                        }
                    }

                    ReadVisibleArea();

                    MFT_OUTPUT_STREAM_INFO info;
                    _transform.GetOutputStreamInfo(0, out info);
                    OutputBufferSize = Math.Max(info.cbSize, _width * _height * 3 / 2);
                    if (OutputBufferSize <= 0) OutputBufferSize = _width * _height * 3 / 2;
                    return;
                }

                Marshal.ReleaseComObject(type);
            }
        }

        /// <summary>
        /// 读取有效画面区域：解码输出常按 16 像素对齐补边，补边像素没被写入会显示成绿条，
        /// 因此用开孔（aperture）裁掉。优先最小显示开孔，其次几何开孔，都没有则按整帧处理。
        /// </summary>
        private void ReadVisibleArea()
        {
            int cropX = 0, cropY = 0, visibleWidth = 0, visibleHeight = 0;

            IMFMediaType current;
            if (_transform.GetOutputCurrentType(0, out current) == 0)
            {
                if (!TryReadAperture(current, MfInterop.MF_MT_MINIMUM_DISPLAY_APERTURE,
                        out cropX, out cropY, out visibleWidth, out visibleHeight)
                    && !TryReadAperture(current, MfInterop.MF_MT_GEOMETRIC_APERTURE,
                        out cropX, out cropY, out visibleWidth, out visibleHeight))
                {
                    cropX = cropY = 0;
                    visibleWidth = visibleHeight = 0;
                }
                Marshal.ReleaseComObject(current);
            }

            // 开孔必须在帧内，数值不合理时退回整帧，避免越界读取
            if (visibleWidth <= 0 || visibleHeight <= 0 || cropX < 0 || cropY < 0
                || cropX + visibleWidth > _width || cropY + visibleHeight > _height)
            {
                cropX = 0;
                cropY = 0;
                visibleWidth = _width;
                visibleHeight = _height;
            }

            _cropX = cropX;
            _cropY = cropY;
            _visibleWidth = visibleWidth;
            _visibleHeight = visibleHeight;

            if (cropX != 0 || cropY != 0 || visibleWidth != _width || visibleHeight != _height)
            {
                Trace(L.Get("S0762") + " " + _width + "x" + _height + L.Get("S0763") + " " + visibleWidth + "x" + visibleHeight
                    + L.Get("S0764") + " " + cropX + "," + cropY + "）");
            }
        }

        /// <summary>
        /// 读取 MFVideoArea 开孔属性（OffsetX/OffsetY 为 float，后接 SIZE）。
        /// 用 GetAllocatedBlob + Marshal.Copy 读取，避免 GetBlob 的数组封送在部分解码器上引发访问冲突。
        /// </summary>
        private static bool TryReadAperture(IMFMediaType type, Guid key, out int x, out int y, out int width, out int height)
        {
            x = 0;
            y = 0;
            width = 0;
            height = 0;

            Guid guid = key;
            IntPtr buffer;
            int size;
            int hr;
            try
            {
                hr = type.GetAllocatedBlob(ref guid, out buffer, out size);
            }
            catch { return false; }

            if (hr != 0 || buffer == IntPtr.Zero) return false;

            try
            {
                if (size < 16) return false;

                var blob = new byte[16];
                Marshal.Copy(buffer, blob, 0, blob.Length);

                x = (int)Math.Round(BitConverter.ToSingle(blob, 0));
                y = (int)Math.Round(BitConverter.ToSingle(blob, 4));
                width = BitConverter.ToInt32(blob, 8);
                height = BitConverter.ToInt32(blob, 12);
                return width > 0 && height > 0;
            }
            finally
            {
                Marshal.FreeCoTaskMem(buffer);
            }
        }

        private IMFSample CreateSample(byte[] data)
        {
            IMFMediaBuffer buffer;
            MfInterop.Check(MfInterop.MFCreateMemoryBuffer(data.Length, out buffer), L.Get("S0765"));
            IntPtr ptr;
            int maxLength, currentLength;
            MfInterop.Check(buffer.Lock(out ptr, out maxLength, out currentLength), L.Get("S0766"));
            Marshal.Copy(data, 0, ptr, data.Length);
            buffer.Unlock();
            buffer.SetCurrentLength(data.Length);

            IMFSample sample;
            MfInterop.Check(MfInterop.MFCreateSample(out sample), L.Get("S0767"));
            sample.AddBuffer(buffer);
            Marshal.ReleaseComObject(buffer);

            sample.SetSampleTime(_sampleTime);
            sample.SetSampleDuration(333333); // 30fps 参考时长，仅用于排序
            _sampleTime += 333333;
            return sample;
        }

        private int Drain()
        {
            int produced = 0;

            while (true)
            {
                // 复用同一套输出样本/缓冲：5MP 下每帧 7.8MB，按 60fps 新建会持续制造大块内存压力
                if (!EnsureOutputSample()) break;
                _outBuffer.SetCurrentLength(0);

                IMFSample outSample = _outSample;
                var dataBuffer = new MFT_OUTPUT_DATA_BUFFER();
                dataBuffer.dwStreamID = 0;
                dataBuffer.pSample = outSample;

                int status;
                int hr = _transform.ProcessOutput(0, 1, ref dataBuffer, out status);
                if (Verbose && _diagOutput++ < 10)
                {
                    Trace("[MFT] ProcessOutput hr=0x" + hr.ToString("X8") + " status=0x" + status.ToString("X8")
                        + " sample=" + (dataBuffer.pSample != null ? L.Get("S0768") : L.Get("S0769")));
                }

                IMFSample producedSample = dataBuffer.pSample;
                bool sampleIsOurs = ReferenceEquals(producedSample, outSample);

                if (dataBuffer.pEvents != IntPtr.Zero)
                {
                    Marshal.Release(dataBuffer.pEvents);
                    dataBuffer.pEvents = IntPtr.Zero;
                }

                if (hr == MfInterop.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    if (!sampleIsOurs && producedSample != null) Marshal.ReleaseComObject(producedSample);
                    // 分辨率/编码参数变化：重新协商输出类型，并按新尺寸重建输出缓冲
                    ReleaseOutputSample();
                    ConfigureOutputType();
                    continue;
                }

                if (hr < 0 || producedSample == null)
                {
                    if (!sampleIsOurs && producedSample != null) Marshal.ReleaseComObject(producedSample);
                    break;
                }

                IMFMediaBuffer buffer;
                if (producedSample.ConvertToContiguousBuffer(out buffer) == 0)
                {
                    IntPtr ptr;
                    int maxLength, currentLength;
                    if (buffer.Lock(out ptr, out maxLength, out currentLength) == 0)
                    {
                        DecodedFrames++;
                        produced++;
                        var handler = FrameDecoded;
                        if (handler != null)
                        {
                            // 未读到开孔时按整帧输出，避免尺寸为 0 导致上层直接丢弃
                            int visibleWidth = _visibleWidth > 0 ? _visibleWidth : _width;
                            int visibleHeight = _visibleHeight > 0 ? _visibleHeight : _height;
                            handler(ptr, currentLength, _width, _height, _cropX, _cropY, visibleWidth, visibleHeight);
                        }
                        buffer.Unlock();
                    }
                    Marshal.ReleaseComObject(buffer);
                }

                // 自己的样本留到下轮复用；MFT 另给的样本用完即释放
                if (!sampleIsOurs) Marshal.ReleaseComObject(producedSample);
            }

            return produced;
        }

        private bool EnsureOutputSample()
        {
            if (_outSample != null && _outBufferSize == OutputBufferSize) return true;

            ReleaseOutputSample();
            try
            {
                MfInterop.Check(MfInterop.MFCreateMemoryBuffer(OutputBufferSize, out _outBuffer), L.Get("S0770"));
                MfInterop.Check(MfInterop.MFCreateSample(out _outSample), L.Get("S0771"));
                _outSample.AddBuffer(_outBuffer);
                _outBufferSize = OutputBufferSize;
                return true;
            }
            catch (Exception ex)
            {
                Trace(L.Get("S0772") + ex.Message);
                ReleaseOutputSample();
                return false;
            }
        }

        private void ReleaseOutputSample()
        {
            if (_outSample != null)
            {
                try { Marshal.ReleaseComObject(_outSample); } catch { }
                _outSample = null;
            }
            if (_outBuffer != null)
            {
                try { Marshal.ReleaseComObject(_outBuffer); } catch { }
                _outBuffer = null;
            }
            _outBufferSize = 0;
        }

        /// <summary>
        /// 从访问单元中提取 SPS(7)/PPS(8)，按 AVCC（4 字节长度前缀）拼成 MF 需要的序列头。
        /// </summary>
        private static byte[] ExtractParameterSets(byte[] au, bool annexB)
        {
            List<byte> result = new List<byte>();
            foreach (var nal in SplitNals(au))
            {
                if (nal.Length == 0) continue;
                int type = nal[0] & 0x1F;
                if (type != 7 && type != 8) continue;

                if (annexB)
                {
                    result.Add(0); result.Add(0); result.Add(0); result.Add(1);
                }
                else
                {
                    int len = nal.Length;
                    result.Add((byte)(len >> 24));
                    result.Add((byte)(len >> 16));
                    result.Add((byte)(len >> 8));
                    result.Add((byte)len);
                }
                result.AddRange(nal);
            }
            return result.Count > 0 ? result.ToArray() : null;
        }

        /// <summary>Annex-B 转 AVCC：每个 NAL 前加 4 字节大端长度。</summary>
        private static byte[] AnnexBToAvcc(byte[] au)
        {
            using (var ms = new MemoryStream(au.Length + 64))
            {
                foreach (var nal in SplitNals(au))
                {
                    if (nal.Length == 0) continue;
                    int len = nal.Length;
                    ms.WriteByte((byte)(len >> 24));
                    ms.WriteByte((byte)(len >> 16));
                    ms.WriteByte((byte)(len >> 8));
                    ms.WriteByte((byte)len);
                    ms.Write(nal, 0, nal.Length);
                }
                return ms.ToArray();
            }
        }

        /// <summary>按起始码拆分 NAL（不含起始码）。</summary>
        private static IEnumerable<byte[]> SplitNals(byte[] data)
        {
            int pos = 0;
            int nalStart = -1;
            while (true)
            {
                int sc = FindStartCode(data, pos);
                if (sc < 0)
                {
                    if (nalStart >= 0 && nalStart < data.Length)
                    {
                        yield return Slice(data, nalStart, data.Length - nalStart);
                    }
                    yield break;
                }

                if (nalStart >= 0)
                {
                    int end = sc;
                    while (end > nalStart && data[end - 1] == 0) end--; // 去掉尾部的 0
                    if (end > nalStart) yield return Slice(data, nalStart, end - nalStart);
                }

                pos = sc + 3;
                nalStart = pos;
            }
        }

        private static int FindStartCode(byte[] data, int from)
        {
            for (int i = Math.Max(from, 0); i + 2 < data.Length; i++)
            {
                if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1) return i;
            }
            return -1;
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            var result = new byte[length];
            Buffer.BlockCopy(data, offset, result, 0, length);
            return result;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _transform.ProcessMessage(MfInterop.MFT_MESSAGE_NOTIFY_END_STREAMING, IntPtr.Zero); } catch { }
            ReleaseOutputSample();
            try { Marshal.ReleaseComObject(_transform); } catch { }
        }
    }
}
