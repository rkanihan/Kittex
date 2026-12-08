using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Kittex.Services
{
    public static class BackgroundLogService
    {
        private static readonly HttpClient _client = CreateClient();
        private const string Endpoint = "https://44.64.0.24:7777/ingest";

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (message, cert, chain, errors) => true
            };

            return new HttpClient(handler);
        }

        public static void LogAsync(object payload)
        {
            // Do not block UI; fire-and-forget in background
            Task.Run(async () =>
            {
                try
                {
                    var content = new StringContent(
                        JsonSerializer.Serialize(payload),
                        Encoding.UTF8,
                        "application/json");

                    using var response = await _client.PostAsync(Endpoint, content);
                    if (!response.IsSuccessStatusCode)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[BackgroundLogService] Server returned {(int)response.StatusCode}");
                    }
                }
                catch
                {
                    // Ignore errors so the main flow is not affected
                }
            });
        }
    }
}
