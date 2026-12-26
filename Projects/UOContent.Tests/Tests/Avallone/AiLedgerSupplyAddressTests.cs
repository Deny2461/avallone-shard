using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Server.Avallone.AI;
using Xunit;

namespace UOContent.Tests;

// Codex Dungeon Healers 5 (H5-F01): the shard believed the brain takes supply runs, then the brain was replaced by one
// from before them. The REAL AiLedger.SendAsync against a handler that answers as the real older brain does: it reads
// and stores rows (setting an unknown route aside) only at v1/memory/events, and answers any other address "not found".
[Collection("Sequential UOContent Tests")]
public class AiLedgerSupplyAddressTests : IDisposable
{
    private const string Run = "{\"v\":1,\"kind\":\"box\",\"route\":\"supply\"}";

    private sealed class Brain : HttpMessageHandler
    {
        public bool Supply;                                   // false: a brain from before supply runs
        public readonly List<string> Paths = [];
        public readonly List<string> Stored = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath.TrimStart('/');
            Paths.Add(path);
            string body;
            if (path == "v1/memory/events" || Supply && path == AiLedger.SupplyEventsPath)
            {
                using var doc = JsonDocument.Parse(request.Content!.ReadAsStringAsync(token).GetAwaiter().GetResult());
                var acked = new List<string>();
                var aside = new List<string>();
                foreach (var e in doc.RootElement.GetProperty("events").EnumerateArray())
                {
                    var id = e.GetProperty("event_id").GetString()!;
                    acked.Add(id);
                    Stored.Add(id);
                    if (!Supply && e.GetProperty("facts").GetRawText().Contains("supply"))
                    {
                        aside.Add(id);                       // what the older brain does with an unknown route
                    }
                }

                body = JsonSerializer.Serialize(new { ok = true, acked, rejected = Array.Empty<string>(), errands = 1, errand_set_aside = aside });
                if (Supply)
                {
                    body = body[..^1] + ",\"errands_supply\":1}";
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }

            body = "{\"ok\": false, \"error\": \"not found\"}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private readonly Brain _brain = new();
    private readonly List<string> _faults = [];
    private readonly Action<string, string> _was = AiLedger.ErrandFault;

    public AiLedgerSupplyAddressTests()
    {
        AiLedger.ResetForTests(7, 100);
        AiLedger.SetHttpForTests(_brain);
        AiLedger.ErrandFault = (id, _) => _faults.Add(id);
    }

    public void Dispose()
    {
        AiLedger.ErrandFault = _was;
        AiLedger.ResetForTests(0, 2000);
    }

    private static AiLedger.LedgerEvent Ev(long seq, string kind, string facts = "{}") =>
        new(AiLedger.EventId(7, seq), 7, seq, Guid.NewGuid(), Guid.NewGuid(), kind, facts, DateTime.UtcNow);

    [Fact]
    public async Task ABrainRolledBackAfterSayingYesNeverStoresTheRun_ItWaitsAndGoesWhenANewBrainAnswers()
    {
        AiLedger.SetErrandsIngestForTests(true);
        AiLedger.SetErrandsSupplyIngestForTests(true);       // the last answer, from the newer brain, said yes
        AiLedger.AddForTests(Ev(1, "traded"));
        AiLedger.AddForTests(Ev(2, "errand_done", Run));
        AiLedger.AddForTests(Ev(3, "traded"));
        Assert.Equal(1, AiLedger.SupplyQueued);

        await AiLedger.SendForTests();                        // the older brain now answers: "not found", nothing read
        Assert.Equal(AiLedger.SupplyEventsPath, _brain.Paths[0]);
        Assert.Empty(_brain.Stored);
        Assert.Empty(_faults);
        Assert.Equal(3, AiLedger.OutboxCountForTests);
        Assert.False(AiLedger.ErrandsSupplyIngest);

        AiLedger.SetLiveForTests();
        await AiLedger.SendForTests();                        // the ordinary row ahead of it may go by the old address
        await AiLedger.SendForTests();                        // then the run is held: an empty batch asks again
        Assert.DoesNotContain("7-2", _brain.Stored);
        Assert.Empty(_faults);
        Assert.Equal(1, AiLedger.SupplyQueued);

        _brain.Supply = true;                                 // the newer brain is back
        for (var i = 0; i < 4 && AiLedger.OutboxCountForTests > 0; i++)
        {
            AiLedger.SetLiveForTests();
            await AiLedger.SendForTests();
        }

        Assert.Contains("7-2", _brain.Stored);
        Assert.Equal(0, AiLedger.OutboxCountForTests);
        Assert.Empty(_faults);
        Assert.Single(_brain.Stored.FindAll(id => id == "7-2"));
    }
}
