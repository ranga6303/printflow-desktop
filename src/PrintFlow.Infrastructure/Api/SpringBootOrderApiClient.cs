using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace PrintFlow.Infrastructure.Api;

public sealed class SpringBootOrderApiClient(HttpClient http, IPdfProcessor pdf) : IOrderApiClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private static string Shop(string id) => $"api/shops/{Uri.EscapeDataString(id)}";
    private static bool Duplex(string sides) => sides switch
    {
        "DUPLEX" => true,
        "SIMPLEX" => false,
        _ => throw new InvalidDataException("Unknown sides mode.")
    };
    public async Task<Order[]> Orders(string shopId, CancellationToken token)
    {
        var orders = await http.GetFromJsonAsync<OrderDto[]>(Shop(shopId) + "/orders", Json, token).ConfigureAwait(false)
        ?? throw new InvalidDataException("Empty order response.");
        return orders.Select(order => new Order(order.OrderId, order.TokenId, [..order.Items.Select(file=>
 {
 var r=file.Request;
 var item=pdf.Load(file.FileName,[..file.Pdf],new(r.ColorMode,Duplex(r.Sides),r.Copies,r.PaperSize,r.PageRange,r.PagesPerSheet,r.Orientation));
 return item with {FileKey=file.FileKey,QuotedPrice=file.QuotedPrice};
 })])).ToArray();
    }
    public async Task<ShopPolicy> Policy(string shopId, CancellationToken token)
    {
        var p = await http.GetFromJsonAsync<PolicyDto>(Shop(shopId) + "/policy", Json, token) ?? throw new InvalidDataException("Missing policy.");
        return new([.. p.Rates.Select(r => new PrintRate(r.ColorMode, Duplex(r.Sides), r.PaperSizeId, r.PaperType, r.PricePerSheet))], p.FirstPageSec, p.PerPageSec);
    }
    public async Task Status(string orderId, string status, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync($"api/orders/{Uri.EscapeDataString(orderId)}/status", new
        {
            status
        }, token);
        response.EnsureSuccessStatusCode();
    }
    private record OrderDto(string OrderId, string TokenId, ItemDto[] Items);
    private record ItemDto(string FileKey, string FileName, RequestDto Request, byte[] Pdf, decimal? QuotedPrice);
    private record RequestDto([property: JsonRequired] ColorMode ColorMode, string Sides, int Copies, string PaperSize, string PageRange, int PagesPerSheet, [property: JsonRequired] Orientation Orientation);
    private record PolicyDto(RateDto[] Rates, int FirstPageSec = 60, int PerPageSec = 30);
    private record RateDto([property: JsonRequired] ColorMode ColorMode, string Sides, string PaperSizeId, string? PaperType, [property: JsonRequired] decimal PricePerSheet);
}
