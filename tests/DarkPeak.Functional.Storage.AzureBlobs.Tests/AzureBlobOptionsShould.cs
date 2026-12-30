using Azure.Storage.Blobs;
using DarkPeak.Functional.Storage.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

public class AzureBlobOptionsShould
{
    [Test]
    public async Task Default_to_the_documented_values()
    {
        var options = new AzureBlobObjectStoreOptions();

        await Assert.That(options.BasePrefix).IsEqualTo(StoragePrefix.Root);
        await Assert.That(options.ListPageSize).IsNull();
        await Assert.That(options.FolderMarkers).IsEqualTo(FolderMarkerHandling.Report);
        await Assert.That(options.BlockSize).IsEqualTo(8L * 1024 * 1024);
        await Assert.That(options.MaxConcurrency).IsEqualTo(4);
    }

    [Test]
    [Arguments(0L, 4, null)]
    [Arguments(-1L, 4, null)]
    [Arguments(2L * 1024 * 1024 * 1024, 4, null)]
    [Arguments(1024L, 0, null)]
    [Arguments(1024L, 4, 0)]
    [Arguments(1024L, 4, 5001)]
    public async Task Refuse_values_that_cannot_work(long blockSize, int concurrency, int? pageSize)
    {
        var options = new AzureBlobObjectStoreOptions { BlockSize = blockSize, MaxConcurrency = concurrency, ListPageSize = pageSize };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            _ = new AzureBlobObjectStore(Fake.Container(new FakeBlobService()), options);
            await Task.CompletedTask;
        });
    }

    [Test]
    public async Task Copy_the_options_so_later_changes_have_no_effect()
    {
        var service = new FakeBlobService();
        var options = new AzureBlobObjectStoreOptions { BasePrefix = Fake.Prefix("first") };
        var store = new AzureBlobObjectStore(Fake.Container(service), options);
        options.BasePrefix = Fake.Prefix("second");

        await Expect.Ok(store.PutAsync(Fake.Key("x"), new MemoryStream([1]), WriteMode.CreateOnly));

        await Assert.That(service.Names()).IsEquivalentTo(new[] { "first/x" });
    }

    [Test]
    public async Task Refuse_a_missing_container()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            _ = new AzureBlobObjectStore(null!);
            await Task.CompletedTask;
        });
    }

    [Test]
    [Arguments(null, 1024L, 1024L)]
    [Arguments(100L, 1024L, 1024L)]
    [Arguments(50_000L * 1024, 1024L, 1024L)]
    [Arguments(50_000L * 1024 + 1, 1024L, 1025L)]
    [Arguments(50_000L * 10_000_000, 1024L, 10_000_000L)]
    public async Task Raise_the_block_size_when_a_declared_length_would_need_more_than_fifty_thousand_blocks(
        long? length, long blockSize, long expected)
    {
        var options = new AzureBlobObjectStoreOptions { BlockSize = blockSize };

        await Assert.That(options.BlockSizeFor(length)).IsEqualTo(expected);
    }

    [Test]
    public async Task Never_plan_a_block_beyond_what_the_service_accepts()
    {
        var options = new AzureBlobObjectStoreOptions();

        await Assert.That(options.BlockSizeFor(long.MaxValue)).IsEqualTo(4000L * 1024 * 1024);
    }

    [Test]
    public async Task Give_the_sdk_explicit_transfer_options_instead_of_its_defaults()
    {
        var options = new AzureBlobObjectStoreOptions { BlockSize = 1024, MaxConcurrency = 3 };

        var staged = options.TransferOptionsFor(null);
        var single = options.SingleRequestTransferOptions();

        await Assert.That(staged.MaximumTransferSize).IsEqualTo(1024L);
        await Assert.That(staged.InitialTransferSize).IsEqualTo(1024L);
        await Assert.That(staged.MaximumConcurrency).IsEqualTo(3);
        await Assert.That(single.InitialTransferSize).IsEqualTo(1025L);
    }
}

public class AzureBlobRegistrationShould
{
    [Test]
    public async Task Register_a_keyed_store_over_a_keyed_container_client()
    {
        var service = new FakeBlobService();
        var services = new ServiceCollection();
        services.AddKeyedSingleton<BlobContainerClient>("archive", (_, _) => Fake.Container(service));
        services.AddAzureBlobObjectStore("archive", sp => sp.GetRequiredKeyedService<BlobContainerClient>("archive"));
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredKeyedService<IObjectStore>("archive");
        await Expect.Ok(store.PutAsync(Fake.Key("reports/a.txt"), new MemoryStream([1, 2]), WriteMode.CreateOnly));

        await Assert.That(service.Names()).IsEquivalentTo(new[] { "reports/a.txt" });
        await Assert.That(store).IsSameReferenceAs(provider.GetRequiredKeyedService<IObjectStore>("archive"));
    }

    [Test]
    public async Task Wrap_the_store_with_telemetry_under_the_azure_blob_provider_name()
    {
        var service = new FakeBlobService();
        var services = new ServiceCollection();
        services.AddAzureBlobObjectStore("archive", _ => Fake.Container(service));
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredKeyedService<IObjectStore>("archive");

        await Assert.That(store).IsNotTypeOf<AzureBlobObjectStore>();
        await Assert.That(store.WithTelemetry(AzureBlobObjectStore.ProviderName)).IsSameReferenceAs(store);
        await Assert.That(AzureBlobObjectStore.ProviderName).IsEqualTo("azure-blob");
    }

    [Test]
    public async Task Apply_the_configured_options()
    {
        var service = new FakeBlobService();
        var services = new ServiceCollection();
        services.AddAzureBlobObjectStore("tenant", _ => Fake.Container(service), o => o.BasePrefix = Fake.Prefix("tenant-9"));
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredKeyedService<IObjectStore>("tenant");
        await Expect.Ok(store.PutAsync(Fake.Key("x"), new MemoryStream([1]), WriteMode.CreateOnly));

        await Assert.That(service.Names()).IsEquivalentTo(new[] { "tenant-9/x" });
    }

    [Test]
    public async Task Keep_two_registrations_apart_by_key()
    {
        var first = new FakeBlobService();
        var second = new FakeBlobService();
        var services = new ServiceCollection();
        services.AddAzureBlobObjectStore("one", _ => Fake.Container(first));
        services.AddAzureBlobObjectStore("two", _ => Fake.Container(second));
        await using var provider = services.BuildServiceProvider();

        await Expect.Ok(provider.GetRequiredKeyedService<IObjectStore>("two")
            .PutAsync(Fake.Key("x"), new MemoryStream([1]), WriteMode.CreateOnly));

        await Assert.That(first.Names()).IsEmpty();
        await Assert.That(second.Names()).IsEquivalentTo(new[] { "x" });
    }

    [Test]
    public async Task Create_the_store_only_when_it_is_first_resolved()
    {
        var created = 0;
        var services = new ServiceCollection();
        services.AddAzureBlobObjectStore("lazy", _ =>
        {
            created++;
            return Fake.Container(new FakeBlobService());
        });
        await using var provider = services.BuildServiceProvider();

        await Assert.That(created).IsEqualTo(0);
        provider.GetRequiredKeyedService<IObjectStore>("lazy");
        provider.GetRequiredKeyedService<IObjectStore>("lazy");

        await Assert.That(created).IsEqualTo(1);
    }

    [Test]
    public async Task Refuse_missing_arguments()
    {
        var services = new ServiceCollection();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            services.AddAzureBlobObjectStore("k", null!);
            await Task.CompletedTask;
        });
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
        {
            services.AddAzureBlobObjectStore(null!, _ => Fake.Container(new FakeBlobService()));
            await Task.CompletedTask;
        });
    }
}
