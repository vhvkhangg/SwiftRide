using Microsoft.EntityFrameworkCore;
using Npgsql;
using SwiftRide.PaymentService.Application.DTOs;
using SwiftRide.PaymentService.Application.Integrations;
using SwiftRide.PaymentService.Application.Services;
using SwiftRide.PaymentService.Domain.Entities;
using SwiftRide.PaymentService.Domain.Enums;
using SwiftRide.PaymentService.Infrastructure.Persistence;
using SwiftRide.PaymentService.Infrastructure.Repositories;
using Xunit;
using static SwiftRide.PaymentService.Tests.Application.PaymentApplicationServiceTests;

namespace SwiftRide.PaymentService.Tests.Integration;

[Collection("Payment database")]
public sealed class PaymentConcurrencyTests
{
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentSameKey_ShouldProduceSinglePaymentAndTwoLedgerRows()
    {
        var connectionString = Environment.GetEnvironmentVariable("SWIFTRIDE_PAYMENT_TEST_DB");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(connectionString),
            "Chỉ chạy khi đã cấu hình SWIFTRIDE_PAYMENT_TEST_DB.");
        var databaseName = new NpgsqlConnectionStringBuilder(connectionString!).Database;
        if (databaseName is null || !databaseName.EndsWith("_test", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Chỉ cho phép integration test trên DB tên kết thúc _test.");

        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<PaymentDbContext>()
            .UseNpgsql(connectionString!).Options;
        await using (var migrate = new PaymentDbContext(options))
            await migrate.Database.MigrateAsync(ct);

        var tripId = Guid.NewGuid();
        var riderId = Guid.NewGuid();
        var driverId = Guid.NewGuid();
        var request = new CreatePaymentRequest(
            tripId, 100_000m, $"race-{Guid.NewGuid():N}",
            $"rider-{riderId:D}", $"driver-{driverId:D}");
        var fakeTrip = new BarrierTripClient(new TripSnapshot(
            tripId, riderId, driverId, 100_000m, TripStatusCode.PaymentPending));

        await using var dbA = new PaymentDbContext(options);
        await using var dbB = new PaymentDbContext(options);
        var serviceA = new PaymentApplicationService(new PaymentRepository(dbA), fakeTrip, Decisions());
        var serviceB = new PaymentApplicationService(new PaymentRepository(dbB), fakeTrip, Decisions());

        // Both read "no payment yet", then race on the unique idempotency key. The loser throws
        // (the consumer's retry then returns the winner's payment), so exactly one row is written.
        var attempts = await Task.WhenAll(
            Attempt(serviceA.ProcessPaymentCommandAsync(request, ct)),
            Attempt(serviceB.ProcessPaymentCommandAsync(request, ct)));
        Assert.Contains(attempts, response => response is not null);

        await using var verify = new PaymentDbContext(options);
        var actual = await verify.Payments.AsNoTracking()
            .Where(p => p.IdempotencyKey == request.IdempotencyKey).ToListAsync(ct);
        var payment = Assert.Single(actual);
        Assert.Equal(PaymentStatus.Succeeded, payment.Status);
        Assert.Equal(2, await verify.LedgerEntries.CountAsync(x => x.PaymentId == payment.Id, ct));
    }

    private static async Task<PaymentResponse?> Attempt(Task<PaymentResponse> call)
    {
        try { return await call; }
        catch (DbUpdateException) { return null; }
    }

    private sealed class BarrierTripClient : ITripServiceClient
    {
        private readonly TripSnapshot _trip;
        private readonly TaskCompletionSource<bool> _bothReached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;

        public BarrierTripClient(TripSnapshot trip) => _trip = trip;

        public async Task<TripSnapshot?> GetByIdAsync(Guid tripId,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _requests) == 2)
                _bothReached.TrySetResult(true);
            await _bothReached.Task.WaitAsync(cancellationToken);
            return _trip;
        }

    }
}
