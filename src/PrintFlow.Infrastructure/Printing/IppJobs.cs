using System.Buffers.Binary;
using System.Text;

namespace PrintFlow.Infrastructure.Printing;

// RFC 8010 wire format, RFC 8011 Get-Jobs. A Windows spool ID is not a device job ID.
internal static class IppJobs
{
    public static byte[] Request(string printer, int id)
    {
        using var stream = new MemoryStream();
        void Field(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Span<byte> length = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)bytes.Length));
            stream.Write(length);
            stream.Write(bytes);
        }
        void Attribute(byte tag, string name, string value)
        {
            stream.WriteByte(tag);
            Field(name);
            Field(value);
        }
        stream.Write([1, 1, 0, 10]);
        Span<byte> requestId = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(requestId, id);
        stream.Write(requestId);
        stream.WriteByte(1);
        Attribute(0x47, "attributes-charset", "utf-8");
        Attribute(0x48, "attributes-natural-language", "en");
        Attribute(0x45, "printer-uri", printer);
        Attribute(0x44, "which-jobs", "all");
        Attribute(0x44, "requested-attributes", "job-name");
        Attribute(0x44, "", "job-state");
        Attribute(0x44, "", "job-state-reasons");
        Attribute(0x44, "", "job-impressions-completed");
        stream.WriteByte(3);
        return stream.ToArray();
    }

    private static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> input)
    {
        if (input.Length < 2) throw new InvalidDataException("Missing IPP length.");
        int length = BinaryPrimitives.ReadUInt16BigEndian(input);
        input = input[2..];
        if (length > input.Length) throw new InvalidDataException("Truncated IPP attribute.");
        var value = input[..length];
        input = input[length..];
        return value;
    }

    public static LivePrinterStatus[] Read(ReadOnlySpan<byte> data, int id, IReadOnlyCollection<Guid> attempts)
    {
        if (data.Length < 10 || data[0] is not (1 or 2) || data[2] != 0 || data[3] != 0
            || BinaryPrimitives.ReadInt32BigEndian(data[4..]) != id || data[8] != 1) return [];
        data = data[9..];
        var jobs = new List<LivePrinterStatus>();
        bool inJob = false;
        string attribute = "";
        Guid? attempt = null;
        int? state = null, impressions = null;
        var reasons = new List<string>();
        while (!data.IsEmpty)
        {
            byte tag = data[0];
            data = data[1..];
            if (tag < 0x10)
            {
                if (attempt is Guid key && attempts.Contains(key))
                {
                    var status = state switch
                    {
                        3 => LiveJobState.Pending,
                        5 => LiveJobState.Processing,
                        4 or 6 or 7 or 8 => LiveJobState.Stopped,
                        9 when reasons is ["job-completed-successfully"] && impressions is > 0 => LiveJobState.Completed,
                        9 when reasons.Contains("job-completed-with-errors") ||
                            reasons.Contains("job-completed-with-warnings") => LiveJobState.Stopped,
                        _ => (LiveJobState?)null
                    };
                    if (status == null || jobs.Any(j => j.Attempt == key)) return [];
                    jobs.Add(new(key, status.Value, impressions));
                }
                if (tag == 3 && data.IsEmpty) return jobs.ToArray();
                if (tag != 2) return [];
                inJob = true;
                attribute = "";
                attempt = null;
                state = impressions = null;
                reasons.Clear();
                continue;
            }
            var name = Field(ref data);
            var value = Field(ref data);
            if (!inJob) continue;
            if (!name.IsEmpty) attribute = Encoding.ASCII.GetString(name);
            switch (attribute)
            {
                case "job-name":
                    if (attempt != null) return [];
                    attempt = tag == 0x42 && Guid.TryParseExact(Encoding.ASCII.GetString(value), "N", out var keyId)
                        && value.Length == 32 ? keyId : Guid.Empty;
                    break;
                case "job-state":
                    if (state != null || tag != 0x23 || value.Length != 4) return [];
                    state = BinaryPrimitives.ReadInt32BigEndian(value);
                    break;
                case "job-state-reasons":
                    if (tag != 0x44) return [];
                    reasons.Add(Encoding.ASCII.GetString(value));
                    break;
                case "job-impressions-completed":
                    if (impressions != null || tag != 0x21 || value.Length != 4) return [];
                    impressions = BinaryPrimitives.ReadInt32BigEndian(value);
                    if (impressions < 0) return [];
                    break;
            }
        }
        return [];
    }
}
