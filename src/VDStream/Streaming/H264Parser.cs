namespace VDStream.Streaming;

/// <summary>H.264 decoder configuration derived from SPS/PPS (AVCC format for WebCodecs).</summary>
public sealed class H264Config
{
    public string Codec { get; }
    public byte[] Sps { get; }
    public byte[] Pps { get; }
    public byte[] Description { get; }

    public H264Config(byte[] sps, byte[] pps)
    {
        Sps = sps;
        Pps = pps;
        if (sps.Length >= 4)
            Codec = $"avc1.{sps[1]:X2}{sps[2]:X2}{sps[3]:X2}";
        else
            Codec = "avc1.640028";

        using var ms = new MemoryStream();
        ms.WriteByte(1); // configurationVersion
        ms.WriteByte(sps.Length > 1 ? sps[1] : (byte)0x64);
        ms.WriteByte(sps.Length > 2 ? sps[2] : (byte)0x00);
        ms.WriteByte(sps.Length > 3 ? sps[3] : (byte)0x28);
        ms.WriteByte(0xFF); // 6 bits reserved + lengthSizeMinusOne = 3 (4-byte NAL lengths)
        ms.WriteByte(0xE1); // 3 bits reserved + numOfSequenceParameterSets = 1
        WriteU16(ms, sps.Length);
        ms.Write(sps, 0, sps.Length);
        ms.WriteByte(1); // numOfPictureParameterSets
        WriteU16(ms, pps.Length);
        ms.Write(pps, 0, pps.Length);
        Description = ms.ToArray();
    }

    public bool Matches(H264Config other) => Sps.AsSpan().SequenceEqual(other.Sps) && Pps.AsSpan().SequenceEqual(other.Pps);

    private static void WriteU16(Stream s, int value)
    {
        s.WriteByte((byte)((value >> 8) & 0xFF));
        s.WriteByte((byte)(value & 0xFF));
    }
}

/// <summary>One complete access unit, NAL units length-prefixed (AVCC).</summary>
public sealed class H264AccessUnit
{
    public byte[] Avcc { get; }
    public bool IsKeyframe { get; }
    public int NalCount { get; }

    public H264AccessUnit(byte[] avcc, bool isKeyframe, int nalCount)
    {
        Avcc = avcc;
        IsKeyframe = isKeyframe;
        NalCount = nalCount;
    }
}

/// <summary>
/// Incremental Annex-B byte stream parser. Splits ffmpeg's raw H.264 output into access units,
/// converts them to 4-byte length-prefixed AVCC samples and raises SPS/PPS config changes.
/// Works with or without AUD NAL units (NVENC/QSV/x264, single or multiple slices per frame).
/// </summary>
public sealed class H264AccessUnitParser
{
    private byte[] _buf = new byte[256 * 1024];
    private int _len;
    private int _scanPos;
    private int _nalStart;
    private bool _haveStart;

    private readonly List<byte[]> _au = new();
    private bool _auHasVcl;
    private bool _auKeyframe;

    private byte[]? _sps;
    private byte[]? _pps;
    private H264Config? _lastConfig;

    public H264Config? CurrentConfig => _lastConfig;

    public event Action<H264Config>? ConfigChanged;
    public event Action<H264AccessUnit>? AccessUnitReady;

    public void Feed(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return;

        EnsureCapacity(_len + data.Length);
        data.CopyTo(_buf.AsSpan(_len));
        _len += data.Length;

        if (!_haveStart)
        {
            var first = FindStartCode(_buf, _scanPos, _len, out var scLen);
            if (first < 0)
            {
                _scanPos = Math.Max(0, _len - 3);
                return;
            }
            _haveStart = true;
            _nalStart = first + scLen;
            _scanPos = _nalStart;
        }

        while (true)
        {
            var next = FindStartCode(_buf, _scanPos, _len, out var scLen);
            if (next < 0)
            {
                _scanPos = Math.Max(_nalStart, _len - 3);
                break;
            }

            var end = next;
            while (end > _nalStart && _buf[end - 1] == 0) end--;
            if (end > _nalStart)
                ProcessNal(_buf.AsSpan(_nalStart, end - _nalStart));

            _nalStart = next + scLen;
            _scanPos = _nalStart;
        }

        Compact();
    }

    public void Flush()
    {
        if (_haveStart && _len > _nalStart)
        {
            var end = _len;
            while (end > _nalStart && _buf[end - 1] == 0) end--;
            if (end > _nalStart)
                ProcessNal(_buf.AsSpan(_nalStart, end - _nalStart));
        }
        _len = 0;
        _nalStart = 0;
        _scanPos = 0;
        _haveStart = false;
        EmitCurrent();
    }

    private void Compact()
    {
        if (_nalStart <= 0) return;
        var remaining = _len - _nalStart;
        if (remaining > 0)
            Buffer.BlockCopy(_buf, _nalStart, _buf, 0, remaining);
        _len = remaining;
        _scanPos = Math.Max(0, _scanPos - _nalStart);
        _nalStart = 0;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buf.Length) return;
        var newSize = _buf.Length;
        while (newSize < required) newSize *= 2;
        Array.Resize(ref _buf, newSize);
    }

    private static int FindStartCode(byte[] buffer, int start, int len, out int codeLength)
    {
        codeLength = 0;
        for (var i = start; i + 2 < len; i++)
        {
            if (buffer[i] == 0 && buffer[i + 1] == 0 && buffer[i + 2] == 1)
            {
                codeLength = 3;
                return i;
            }
        }
        return -1;
    }

    private void ProcessNal(ReadOnlySpan<byte> nal)
    {
        if (nal.Length == 0) return;
        var type = nal[0] & 0x1F;

        switch (type)
        {
            case 9: // access unit delimiter
                if (_auHasVcl) EmitCurrent();
                return;

            case 12: // filler data
                return;

            case 7: // SPS
                if (_auHasVcl) EmitCurrent();
                _sps = nal.ToArray();
                _au.Add(_sps);
                MaybeUpdateConfig();
                return;

            case 8: // PPS
                if (_auHasVcl) EmitCurrent();
                _pps = nal.ToArray();
                _au.Add(_pps);
                MaybeUpdateConfig();
                return;

            case 6: // SEI
                if (_auHasVcl) EmitCurrent();
                _au.Add(nal.ToArray());
                return;

            case 1:
            case 5:
            {
                // first_mb_in_slice == 0 has its first bit set (Exp-Golomb ue(v)).
                var firstSliceOfPicture = nal.Length < 2 || (nal[1] & 0x80) != 0;
                if (_auHasVcl && firstSliceOfPicture) EmitCurrent();
                if (type == 5) _auKeyframe = true;
                _au.Add(nal.ToArray());
                _auHasVcl = true;
                return;
            }

            case 2:
            case 3:
            case 4: // data partitions
                _au.Add(nal.ToArray());
                _auHasVcl = true;
                return;

            default:
                // Other non-VCL NAL units (e.g. SPS extension) belong to the next access unit.
                if (_auHasVcl) EmitCurrent();
                _au.Add(nal.ToArray());
                return;
        }
    }

    private void MaybeUpdateConfig()
    {
        if (_sps == null || _pps == null) return;
        if (_lastConfig != null && _lastConfig.Sps.AsSpan().SequenceEqual(_sps) && _lastConfig.Pps.AsSpan().SequenceEqual(_pps))
            return;

        var config = new H264Config(_sps, _pps);
        _lastConfig = config;
        ConfigChanged?.Invoke(config);
    }

    private void EmitCurrent()
    {
        if (!_auHasVcl || _au.Count == 0)
            return;

        var total = 0;
        foreach (var nal in _au) total += 4 + nal.Length;
        var avcc = new byte[total];
        var pos = 0;
        foreach (var nal in _au)
        {
            avcc[pos++] = (byte)((nal.Length >> 24) & 0xFF);
            avcc[pos++] = (byte)((nal.Length >> 16) & 0xFF);
            avcc[pos++] = (byte)((nal.Length >> 8) & 0xFF);
            avcc[pos++] = (byte)(nal.Length & 0xFF);
            Buffer.BlockCopy(nal, 0, avcc, pos, nal.Length);
            pos += nal.Length;
        }

        var unit = new H264AccessUnit(avcc, _auKeyframe, _au.Count);
        _au.Clear();
        _auHasVcl = false;
        _auKeyframe = false;
        AccessUnitReady?.Invoke(unit);
    }
}
