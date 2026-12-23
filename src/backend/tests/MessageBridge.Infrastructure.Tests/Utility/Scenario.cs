using System.Net;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf.WellKnownTypes;
using MessageBridge.Application.Templates;
using MessageBridge.Contracts.V2;
using MessageBridge.Infrastructure.Catalog;
using MessageBridge.Infrastructure.Delivery;
using MessageBridge.Infrastructure.Persistence;
using MessageBridge.Infrastructure.Providers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace MessageBridge.Infrastructure.Tests.Utility;

internal sealed class Scenario : IDisposable, IPrivateFiles
{
    private readonly string _name = "TEST_" + Guid.NewGuid().ToString("N");
    private readonly string _secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private readonly Capture _capture = new();
    private readonly HttpClient _http;
    internal MessageBridgeDbContext Db { get; }
    internal CatalogSettings Settings { get; } = new();
    internal TemplateCatalog Catalog { get; }
    internal EphemeralDataProtectionProvider Keys { get; } = new();
    internal CatalogClient Client { get; }
    internal Func<Task>? DuringRead { get; set; }
    internal int Reads { get; private set; }
    internal MediaClient Media => new(_http, Settings);
    internal List<string> Requests => _capture.Requests;
    internal Queue<string> Responses => _capture.Responses;
    internal HttpStatusCode NextStatus { set => _capture.NextStatus = value; }
    internal System.Net.Http.Headers.RetryConditionHeaderValue? RetryAfter { set => _capture.RetryAfter = value; }
    internal byte[] Pdf { get; set; } = Invoice();

    private static byte[] Invoice()
    {
        using var stream = typeof(Scenario).Assembly.GetManifestResourceStream("invoice.pdf")!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal Binding Binding => Settings.Bindings["retail"];

    private readonly ServiceProvider? _services;

    // The EF in-memory provider normally reports no active transaction. Model the lifetime
    // of the dispatch boundary here. Commit, rollback and locking are tested on PostgreSQL.
    private static IDbContextTransactionManager Transactions()
    {
        var manager = Substitute.For<IDbContextTransactionManager>();
        IDbContextTransaction? current = null;
        manager.CurrentTransaction.Returns(_ => current);
        manager.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (current != null)
            {
                throw new InvalidOperationException("Nested transaction");
            }
            var tx = Substitute.For<IDbContextTransaction>();
            tx.DisposeAsync().Returns(_ =>
            {
                current = null;
                return ValueTask.CompletedTask;
            });
            current = tx;
            return Task.FromResult(tx);
        });
        return manager;
    }

    public Scenario(bool simulate = false, bool trackTransactions = false)
    {
        var options = new DbContextOptionsBuilder<MessageBridgeDbContext>().UseInMemoryDatabase(_name)
            .ConfigureWarnings(x => x.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        if (trackTransactions)
        {
            _services = new ServiceCollection().AddEntityFrameworkInMemoryDatabase()
                .AddSingleton<IModelCustomizer, TestModel>().AddScoped(_ => Transactions()).BuildServiceProvider();
            options.UseInternalServiceProvider(_services);
        }
        else
        {
            options.ReplaceService<IModelCustomizer, TestModel>();
        }
        Db = new MessageBridgeDbContext(options.Options);
        Environment.SetEnvironmentVariable(_name, _secret);
        Environment.SetEnvironmentVariable(_name + "_token", new string('t', 42));
        Environment.SetEnvironmentVariable(_name + "_digest", new string('d', 42));
        Settings.MetaAppId = "123456";
        Settings.ProviderWrites = true;
        Settings.Sender = new WhatsAppOptions
        {
            Mode = simulate ? WhatsAppMode.Simulated : WhatsAppMode.MetaTest,
            WabaId = "999999",
            GraphVersion = "v25.0",
            AllowedTestSenderId = "123456",
            PhoneNumberId = "123456",
            AllowedTestRecipient = "+12025550123",
            TokenEnvironmentVariable = _name + "_token",
            DigestKeyEnvironmentVariable = _name + "_digest"
        };
        Settings.Bindings["retail"] = new Binding { KeyVariable = _name, Policy = "Allow" };
        Catalog = new TemplateCatalog(Db, Settings, Keys);
        _http = new HttpClient(_capture);
        Client = new CatalogClient(_http, Settings, Keys);
    }

    internal async Task<Revision> SetupAsync(Draft draft)
    {
        foreach (var app in new[] { "retail", "garage", "unassigned" })
        {
            Db.Add(new Product
            {
                Scope = Settings.Scope,
                ApplicationId = app,
                Tenants = ["shop-demo"],
                Prefixes = [$"https://{app}.example.com/invoices/"]
            });
        }
        await Db.SaveChangesAsync();
        var r = new Revision
        {
            Scope = Settings.Scope,
            Key = draft.Key,
            Locale = draft.Locale,
            Variant = draft.Variant,
            Draft = draft,
            Number = 1,
            Status = "Approved",
            Category = draft.Category,
            ProviderId = "12345",
            Observed = DateTimeOffset.UtcNow.AddSeconds(-1)
        };
        Db.Add(r);
        await Db.SaveChangesAsync();
        await Catalog.PublishAsync("retail", draft.Key, draft.Locale, Change(r), "alpha");
        return r;
    }

    internal FileRegistration File() => new("shop-demo", "invoice-1", "etag", "application/pdf", Pdf.Length,
        "receipt.pdf", Convert.ToHexString(SHA256.HashData(Pdf)), DateTimeOffset.UtcNow.AddHours(2), true);

    internal static Decision Change(Revision r, int version = 0, string action = "Publish") =>
        new(r.Id, r.Variant, version, action, "synthetic check", null);

    internal static SendUtilityCommand Request(Draft draft)
    {
        var c = new SendUtilityCommand
        {
            MessageId = Guid.NewGuid().ToString("N"),
            ApplicationId = "retail",
            TenantId = "shop-demo",
            TemplateId = draft.Key,
            LanguageCode = draft.Locale,
            PhoneNumber = "+12025550123",
            RequestedAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(-1)),
            ExpiresAtUtc = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddHours(1)),
            TransactionRef = "sale-1042",
            CorrelationId = "trace-1",
            ConsentRef = "consent-7"
        };
        c.BodyParameters.AddRange(draft.BodyFields.Select(f => new ComponentValue { Name = f.Name, Value = f.Example }));
        if (draft.Variant == "Attachment")
        {
            c.Document = new Document { ObjectRef = "invoice-1" };
        }
        if (draft.Variant == "SecureLink")
        {
            c.Document = new Document { DeliveryMode = "SecureLink", Url = draft.Buttons[0].Prefix + "a%2Fb%3D" };
        }
        return c;
    }

    internal UtilityDelivery Sender(SubmitUtility submit) => new(Db, Catalog, Settings, this, Media, submit);

    internal Task<string> SendAsync(SendUtilityCommand c, SubmitUtility? submit = null)
    {
        Db.ChangeTracker.Clear();
        var sender = Sender(submit ?? new MetaCloudApiSender(_http, Options.Create(Settings.Sender)).SubmitAsync);
        var route = Settings.Environment + ":" + UtilityWire.Route("retail");
        var job = new UtilityJob("retail", route, UtilityWire.Seal(c, route, _secret).Payload);
        return sender.DeliverAsync(job, default);
    }

    public async Task<byte[]> ReadAsync(RegisteredFile file, CancellationToken token)
    {
        Reads++;
        if (DuringRead != null)
        {
            await DuringRead();
        }
        return Pdf;
    }

    public void Dispose()
    {
        Db.Dispose();
        _services?.Dispose();
        _http.Dispose();
        Environment.SetEnvironmentVariable(_name, null);
        Environment.SetEnvironmentVariable(_name + "_token", null);
        Environment.SetEnvironmentVariable(_name + "_digest", null);
    }

    private sealed class TestModel(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            modelBuilder.Entity<MessageProcessingRecord>().Ignore(x => x.ProviderMetadata);
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];
        internal Queue<string> Responses { get; } = new();
        internal HttpStatusCode? NextStatus { get; set; }
        internal System.Net.Http.Headers.RetryConditionHeaderValue? RetryAfter { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content == null ? "" : Encoding.UTF8.GetString(await request.Content.ReadAsByteArrayAsync(token));
            Requests.Add(request.RequestUri!.AbsolutePath + " " + body);
            var response = Responses.Dequeue();
            if (response == "timeout")
            {
                throw new TaskCanceledException();
            }
            var status = NextStatus ?? response switch
            {
                "not-found" => HttpStatusCode.NotFound,
                "outage" => HttpStatusCode.BadGateway,
                "throttle" => HttpStatusCode.TooManyRequests,
                _ when response.StartsWith("{\"error\"", StringComparison.Ordinal) => HttpStatusCode.BadRequest,
                _ => HttpStatusCode.OK
            };
            NextStatus = null;
            var reply = new HttpResponseMessage(status) { Content = new StringContent(response) };
            reply.Headers.RetryAfter = RetryAfter;
            RetryAfter = null;
            return reply;
        }
    }
}
