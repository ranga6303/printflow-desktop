using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace PrintFlow.Infrastructure.Storage;

public sealed class JsonQueueProfileStore(string? directory = null) : IQueueProfileStore
{
    private readonly string root = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintFlow", "profiles");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
    private string FileFor(string queue) => Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(queue))) + ".json");
    public QueueProfile Load(string queue)
    {
        var path = FileFor(queue);
        if (!File.Exists(path))
            return new(queue, new());
        var profile = JsonSerializer.Deserialize<QueueProfile>(File.ReadAllBytes(path), Json);
        if (profile?.Queue != queue || profile.Settings == null)
            throw new InvalidDataException("Invalid queue profile.");
        return profile;
    }
    public void Save(QueueProfile profile)
    {
        Directory.CreateDirectory(root);
        var file = FileFor(profile.Queue);
        var temp = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(profile, Json));
            File.Move(temp, file, true);
        }
        finally { File.Delete(temp); }
    }
}
