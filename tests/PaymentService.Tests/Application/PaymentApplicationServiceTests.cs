using Moq;
using SwiftRide.PaymentService.Application.DTOs;
using SwiftRide.PaymentService.Application.Integrations;
using SwiftRide.PaymentService.Application.Services;
using SwiftRide.PaymentService.Domain.Entities;
using SwiftRide.PaymentService.Domain.Enums;
using SwiftRide.PaymentService.Domain.Exceptions;
using SwiftRide.PaymentService.Domain.Repositories;
using Xunit;
using SwiftRide.PaymentService.Application.Exceptions;

namespace SwiftRide.PaymentService.Tests.Application;

public sealed class PaymentApplicationServiceTests
{
    private readonly Mock<IPaymentRepository> _repo = new();
    private readonly Mock<ITripServiceClient> _trip = new();
    private readonly PaymentApplicationService _service;

    public PaymentApplicationServiceTests()
    {
        _service = new PaymentApplicationService(_repo.Object, _trip.Object, Decisions());
        _repo.Setup(x => x.AddAsync(It.IsAny<Payment>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _repo.Setup(x => x.AddLedgerEntriesAsync(
                It.IsAny<IEnumerable<LedgerEntry>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _repo.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    /// <summary>Real Wallet/Card strategies, registered the same way as in Program.cs.</summary>
    internal static IPaymentDecisionService Decisions() =>
        new PaymentMethodDecisionService(PaymentMethodFactoryTests.Factory());

    private static (CreatePaymentRequest request, TripSnapshot trip) NewRequest()
    {
        var tripId = Guid.NewGuid();
        var rider = Guid.NewGuid();
        var driver = Guid.NewGuid();
        return (new CreatePaymentRequest(tripId, 100_000m, Guid.NewGuid().ToString("N"),
                $"rider-{rider:D}", $"driver-{driver:D}"),
            new TripSnapshot(tripId, rider, driver, 100_000m, TripStatusCode.PaymentPending));
    }

    private static Payment NewSucceededPayment(Guid tripId)
    {
        var payment = Payment.Create(
            tripId,
            100_000m,
            Guid.NewGuid().ToString("N"),
            "rider-001",
            "driver-001");

        payment.MarkSucceeded();
        return payment;
    }

    [Fact]
    public async Task ProcessCommand_ExistingKeyDifferentPayer_ShouldReject()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(request.TripId, request.Amount, request.IdempotencyKey,
            "some-other-payer", request.PayeeAccount);
        existing.MarkSucceeded();
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(request.IdempotencyKey,
            It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        await Assert.ThrowsAsync<PaymentCommandRejectedException>(() =>
            _service.ProcessPaymentCommandAsync(request, TestContext.Current.CancellationToken));
        _repo.Verify(x => x.AddAsync(It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refund_SucceededPayment_ShouldAppendReversals()
    {
        var payment = Payment.Create(Guid.NewGuid(), 100_000m, "refund-key", "rider-001", "driver-001");
        payment.MarkSucceeded();
        var entries = new[]
        {
            LedgerEntry.Create(payment.Id, LedgerEntryType.Debit, "rider-001", 100_000m),
            LedgerEntry.Create(payment.Id, LedgerEntryType.Credit, "driver-001", 100_000m)
        };
        _repo.Setup(x => x.GetByIdAsync(payment.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);
        _repo.Setup(x => x.GetLedgerEntriesByPaymentIdAsync(payment.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(entries);

        var result = await _service.RefundPaymentAsync(payment.Id, TestContext.Current.CancellationToken);
        Assert.Equal(PaymentStatus.Refunded.ToString(), result.Status);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.Is<IEnumerable<LedgerEntry>>(e => e.Count() == 2 &&
                e.Any(x => x.Type == LedgerEntryType.Credit && x.Account == "rider-001") &&
                e.Any(x => x.Type == LedgerEntryType.Debit && x.Account == "driver-001")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Refund_MissingPayment_ShouldThrow()
    {
        var id = Guid.NewGuid();
        _repo.Setup(x => x.GetByIdAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            _service.RefundPaymentAsync(id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetById_ExistingPayment_ShouldReturn()
    {
        var p = Payment.Create(Guid.NewGuid(), 100_000m, "get-key", "rider-001", "driver-001");
        _repo.Setup(x => x.GetByIdAsync(p.Id, It.IsAny<CancellationToken>())).ReturnsAsync(p);
        var result = await _service.GetPaymentByIdAsync(p.Id, TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(p.Id, result.Id);
    }

    [Fact]
    public async Task Refund_PendingPayment_ShouldThrow()
    {
        var p = Payment.Create(Guid.NewGuid(), 100_000m, "pending", "rider-001", "driver-001");
        _repo.Setup(x => x.GetByIdAsync(p.Id, It.IsAny<CancellationToken>())).ReturnsAsync(p);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.RefundPaymentAsync(p.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GetByTripId_Existing_ShouldReturnPayment()
    {
        // The saga always pays with the canonical key, so the lookup is by that key only.
        var tripId = Guid.NewGuid();
        var key = $"trip-{tripId:N}-payment-v1";
        var existing = Payment.Create(tripId, 100_000m, key, "rider-001", "driver-001");
        existing.MarkSucceeded();

        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
                key,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var result = await _service.GetPaymentByTripIdAsync(
            tripId, TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.Equal(existing.Id, result.Id);
        Assert.Equal(tripId, result.TripId);
        Assert.Equal("Succeeded", result.Status);
    }

    [Fact]
    public async Task GetByTripId_Missing_ShouldReturnNull()
    {
        var tripId = Guid.NewGuid();

        _repo.Setup(x => x.GetSettledByTripIdAsync(
                tripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null);

        var result = await _service.GetPaymentByTripIdAsync(
            tripId, TestContext.Current.CancellationToken);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetByTripId_EmptyId_ShouldThrow()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.GetPaymentByTripIdAsync(
                Guid.Empty,
                TestContext.Current.CancellationToken));

        _repo.Verify(x => x.GetSettledByTripIdAsync(
            It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }


    [Fact]
    public async Task GetByTripId_FailedPayment_ShouldReturnFailureDetails()
    {
        var tripId = Guid.NewGuid();
        var key = $"trip-{tripId:N}-payment-v1";

        var failed = Payment.Create(
            tripId,
            100_000m,
            key,
            $"rider-{Guid.NewGuid():D}",
            $"driver-{Guid.NewGuid():D}");

        failed.MarkFailed(
            "PAYMENT_DECLINED",
            "Thanh toán bị từ chối.");

        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
                key,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(failed);

        var response = await _service.GetPaymentByTripIdAsync(
            tripId,
            TestContext.Current.CancellationToken);

        Assert.NotNull(response);
        Assert.Equal(failed.Id, response.Id);
        Assert.Equal("Failed", response.Status);
        Assert.Equal("PAYMENT_DECLINED", response.FailureCode);
        Assert.Equal(
            "Thanh toán bị từ chối.",
            response.FailureReason);

        _repo.Verify(x => x.GetSettledByTripIdAsync(
            It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }


    [Fact]
    public async Task Refund_InvalidLedger_ShouldReject()
    {
        var payment = NewSucceededPayment(Guid.NewGuid());

        var invalidLedger = new[]
        {
            LedgerEntry.Create(
                payment.Id,
                LedgerEntryType.Debit,
                payment.PayerAccount,
                payment.Amount)
        };

        _repo.Setup(x => x.GetByIdAsync(
                payment.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);

        _repo.Setup(x => x.GetLedgerEntriesByPaymentIdAsync(
                payment.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(invalidLedger);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.RefundPaymentAsync(
                payment.Id,
                TestContext.Current.CancellationToken));

        Assert.Equal(PaymentStatus.Succeeded, payment.Status);

        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Refund_ConcurrencyConflict_ShouldPropagate()
    {
        var payment = NewSucceededPayment(Guid.NewGuid());

        var entries = new[]
        {
            LedgerEntry.Create(
                payment.Id,
                LedgerEntryType.Debit,
                payment.PayerAccount,
                payment.Amount),

            LedgerEntry.Create(
                payment.Id,
                LedgerEntryType.Credit,
                payment.PayeeAccount,
                payment.Amount)
        };

        _repo.Setup(x => x.GetByIdAsync(
                payment.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(payment);

        _repo.Setup(x => x.GetLedgerEntriesByPaymentIdAsync(
                payment.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(entries);

        _repo.Setup(x => x.SaveChangesAsync(
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConcurrentPaymentUpdateException(
                new Exception("Simulated concurrency conflict")));

        await Assert.ThrowsAsync<ConcurrentPaymentUpdateException>(
            () => _service.RefundPaymentAsync(
                payment.Id,
                TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.Is<IEnumerable<LedgerEntry>>(
                x => x.Count() == 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessCommand_Card_StoresAndReturnsTheMethod()
    {
        var (request, snapshot) = NewRequest();
        request = request with { PaymentMethod = PaymentMethodType.Card };
        _trip.Setup(x => x.GetByIdAsync(request.TripId, It.IsAny<CancellationToken>())).ReturnsAsync(snapshot);
        Payment? stored = null;
        _repo.Setup(x => x.AddAsync(It.IsAny<Payment>(), It.IsAny<CancellationToken>()))
            .Callback<Payment, CancellationToken>((payment, _) => stored = payment).Returns(Task.CompletedTask);

        var result = await _service.ProcessPaymentCommandAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(PaymentStatus.Succeeded.ToString(), result.Status);
        Assert.Equal("Card", result.PaymentMethod);
        Assert.Equal(PaymentMethodType.Card, stored!.PaymentMethod);
    }

    [Fact]
    public async Task ProcessCommand_CardOverLimit_StoresDeclinedCardPayment()
    {
        var tripId = Guid.NewGuid();
        var amount = 5_000_001m;
        var (rider, driver) = (Guid.NewGuid(), Guid.NewGuid());
        var request = new CreatePaymentRequest(tripId, amount, Guid.NewGuid().ToString("N"), $"rider-{rider:D}", $"driver-{driver:D}", PaymentMethodType.Card);
        _trip.Setup(x => x.GetByIdAsync(tripId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TripSnapshot(tripId, rider, driver, amount, TripStatusCode.PaymentPending));

        var result = await _service.ProcessPaymentCommandAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(PaymentStatus.Failed.ToString(), result.Status);
        Assert.Equal("PAYMENT_DECLINED", result.FailureCode);
        Assert.Equal("Card", result.PaymentMethod);
        _repo.Verify(x => x.AddLedgerEntriesAsync(It.IsAny<IEnumerable<LedgerEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessCommand_SameKeyDifferentMethod_IsRejectedAsDifferentPayload()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(request.TripId, request.Amount, request.IdempotencyKey, request.PayerAccount, request.PayeeAccount);
        existing.MarkSucceeded();
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(request.IdempotencyKey, It.IsAny<CancellationToken>())).ReturnsAsync(existing);

        await Assert.ThrowsAsync<PaymentCommandRejectedException>(() => _service.ProcessPaymentCommandAsync(
            request with { PaymentMethod = PaymentMethodType.Card }, TestContext.Current.CancellationToken));
        Assert.Equal("Wallet", PaymentResponse.From(existing).PaymentMethod);
    }

    [Fact]
    public async Task ProcessCommand_NewPayment_ShouldValidateTripWithoutMarkPaid()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

        var result = await _service.ProcessPaymentCommandAsync(
            request,
            TestContext.Current.CancellationToken);

        Assert.Equal(PaymentStatus.Succeeded.ToString(), result.Status);
        Assert.False(result.IsTripSynced);

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.Is<IEnumerable<LedgerEntry>>(entries => entries.Count() == 2),
            It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Once);

        _trip.Verify(x => x.GetByIdAsync(
            request.TripId,
            It.IsAny<CancellationToken>()), Times.Once);
        _trip.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_ExistingKey_ShouldReturnSamePayment()
    {
        var (request, _) = NewRequest();

        var existing = Payment.Create(
            request.TripId,
            request.Amount,
            request.IdempotencyKey,
            request.PayerAccount,
            request.PayeeAccount);

        existing.MarkSucceeded();

        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
                request.IdempotencyKey,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var result = await _service.ProcessPaymentCommandAsync(
            request,
            TestContext.Current.CancellationToken);

        Assert.Equal(existing.Id, result.Id);

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(),
            It.IsAny<CancellationToken>()), Times.Never);

        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);

        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);

        _trip.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_SameTripDifferentKey_ShouldReject()
    {
        var (request, _) = NewRequest();

        var existing = Payment.Create(
            request.TripId,
            request.Amount,
            "different-original-key",
            request.PayerAccount,
            request.PayeeAccount);

        existing.MarkSucceeded();

        _repo.Setup(x => x.GetSettledByTripIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        await Assert.ThrowsAsync<PaymentCommandRejectedException>(
            () => _service.ProcessPaymentCommandAsync(
                request,
                TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(),
            It.IsAny<CancellationToken>()), Times.Never);

        _trip.VerifyNoOtherCalls();
    }


    [Fact]
    public async Task ProcessCommand_ConcurrentDuplicateKey_ShouldReuseWinner()
    {
        var (request, snapshot) = NewRequest();
        var winner = Payment.Create(
            request.TripId,
            request.Amount,
            request.IdempotencyKey,
            request.PayerAccount,
            request.PayeeAccount);
        winner.MarkSucceeded();

        _repo.SetupSequence(x => x.GetByIdempotencyKeyAsync(
                request.IdempotencyKey,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null)
            .ReturnsAsync(winner);
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);
        _repo.Setup(x => x.SaveChangesAsync(
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DuplicateIdempotencyKeyException(
                new Exception("Simulated unique violation")));

        var response = await _service.ProcessPaymentCommandAsync(
            request,
            TestContext.Current.CancellationToken);

        Assert.Equal(winner.Id, response.Id);
        _trip.Verify(x => x.GetByIdAsync(
            request.TripId,
            It.IsAny<CancellationToken>()), Times.Once);
        _trip.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_SameKeyDifferentAmount_ShouldReject()
    {
        var (request, _) = NewRequest();

        var existing = Payment.Create(
        request.TripId,
        request.Amount + 1000m,
        request.IdempotencyKey,
        request.PayerAccount,
        request.PayeeAccount);
        existing.MarkSucceeded();
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
        request.IdempotencyKey,
        It.IsAny<CancellationToken>()))
        .ReturnsAsync(existing);
        await Assert.ThrowsAsync<PaymentCommandRejectedException>(
        () => _service.ProcessPaymentCommandAsync(
        request,
        TestContext.Current.CancellationToken));
        _repo.Verify(x => x.AddAsync(
        It.IsAny<Payment>(),
        It.IsAny<CancellationToken>()), Times.Never);
        _trip.VerifyNoOtherCalls();
    }
    [Fact]
    public async Task ProcessCommand_SameKeyRefunded_ShouldReject()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(
        request.TripId,
        request.Amount,
        request.IdempotencyKey,
        request.PayerAccount,
        request.PayeeAccount);
        existing.MarkSucceeded();
        existing.Refund();
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
        request.IdempotencyKey,
        It.IsAny<CancellationToken>()))
        .ReturnsAsync(existing);
        await Assert.ThrowsAsync<PaymentCommandRejectedException>(
        () => _service.ProcessPaymentCommandAsync(
        request,
        TestContext.Current.CancellationToken));
        _repo.Verify(x => x.SaveChangesAsync(
        It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task ProcessCommand_RefundedTripDifferentKey_ShouldReject()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(
        request.TripId,
        request.Amount,
        "original-key",
        request.PayerAccount,
        request.PayeeAccount);
        existing.MarkSucceeded();
        existing.Refund();
        _repo.Setup(x => x.GetSettledByTripIdAsync(
        request.TripId,
        It.IsAny<CancellationToken>()))
        .ReturnsAsync(existing);
        await Assert.ThrowsAsync<PaymentCommandRejectedException>(
        () => _service.ProcessPaymentCommandAsync(
        request,
        TestContext.Current.CancellationToken));
        _repo.Verify(x => x.AddAsync(
        It.IsAny<Payment>(),
        It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task ProcessCommand_AfterDuplicateConflict_ShouldReuseWinner()
    {
        var (request, snapshot) = NewRequest();
        var winner = Payment.Create(
            request.TripId,
            request.Amount,
            request.IdempotencyKey,
            request.PayerAccount,
            request.PayeeAccount);
        winner.MarkSucceeded();

        _repo.SetupSequence(x => x.GetByIdempotencyKeyAsync(
                request.IdempotencyKey,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Payment?)null)
            .ReturnsAsync(winner);
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);
        _repo.Setup(x => x.SaveChangesAsync(
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DuplicateIdempotencyKeyException(
                new Exception("Simulated concurrent insert")));

        var response = await _service.ProcessPaymentCommandAsync(
            request,
            TestContext.Current.CancellationToken);

        Assert.Equal(winner.Id, response.Id);
        Assert.Equal("Succeeded", response.Status);
        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Once);
        _trip.Verify(x => x.GetByIdAsync(
            request.TripId,
            It.IsAny<CancellationToken>()), Times.Once);
        _trip.VerifyNoOtherCalls();
    }

    private async Task AssertCommandRejectedBeforePersistingAsync(
        CreatePaymentRequest request)
    {
        await Assert.ThrowsAsync<PaymentCommandRejectedException>(
            () => _service.ProcessPaymentCommandAsync(
                request,
                TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);
        _trip.Verify(x => x.GetByIdAsync(
            request.TripId,
            It.IsAny<CancellationToken>()), Times.Once);
        _trip.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_TripNotFound_ShouldRejectBeforePersisting()
    {
        var (request, _) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((TripSnapshot?)null);

        await AssertCommandRejectedBeforePersistingAsync(request);
    }

    [Fact]
    public async Task ProcessCommand_TripNotPaymentPending_ShouldRejectBeforePersisting()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { Status = TripStatusCode.PickedUp });

        await AssertCommandRejectedBeforePersistingAsync(request);
    }

    [Fact]
    public async Task ProcessCommand_TripAmountMismatch_ShouldRejectBeforePersisting()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { FareEstimate = request.Amount + 1000m });

        await AssertCommandRejectedBeforePersistingAsync(request);
    }

    [Fact]
    public async Task ProcessCommand_TripPayeeMismatch_ShouldRejectBeforePersisting()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot with { DriverId = Guid.NewGuid() });

        await AssertCommandRejectedBeforePersistingAsync(request);
    }

    [Fact]
    public async Task ProcessCommand_DecisionDeclined_ShouldPersistFailedWithoutLedger()
    {
        var (request, snapshot) = NewRequest();
        var decision = new Mock<IPaymentDecisionService>(MockBehavior.Strict);
        decision.Setup(x => x.DecideAsync(
                snapshot,
                request,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentDecision(
                false,
                "PAYMENT_DECLINED",
                "Thanh toán bị từ chối."));

        _trip.Setup(x => x.GetByIdAsync(
                request.TripId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

        Payment? persisted = null;
        _repo.Setup(x => x.AddAsync(
                It.IsAny<Payment>(),
                It.IsAny<CancellationToken>()))
            .Callback<Payment, CancellationToken>((payment, _) => persisted = payment)
            .Returns(Task.CompletedTask);

        var service = new PaymentApplicationService(
            _repo.Object, _trip.Object, decision.Object);

        var response = await service.ProcessPaymentCommandAsync(
            request, TestContext.Current.CancellationToken);

        Assert.Equal("Failed", response.Status);
        Assert.Equal("PAYMENT_DECLINED", response.FailureCode);
        Assert.Equal("Thanh toán bị từ chối.", response.FailureReason);
        Assert.NotNull(persisted);
        Assert.Equal(PaymentStatus.Failed, persisted.Status);
        Assert.Equal(persisted.Id, response.Id);
        Assert.False(persisted.IsTripSynced);
        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Once);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Once);
        decision.VerifyAll();
    }

    [Fact]
    public async Task ProcessCommand_ExistingFailed_ShouldReturnOriginalFailureWithoutWrites()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(
            request.TripId, request.Amount, request.IdempotencyKey,
            request.PayerAccount, request.PayeeAccount);
        existing.MarkFailed("PAYMENT_DECLINED", "Tài khoản không đủ số dư.");
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
                request.IdempotencyKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var decision = new Mock<IPaymentDecisionService>(MockBehavior.Strict);
        var service = new PaymentApplicationService(
            _repo.Object, _trip.Object, decision.Object);

        var first = await service.ProcessPaymentCommandAsync(
            request, TestContext.Current.CancellationToken);
        var second = await service.ProcessPaymentCommandAsync(
            request, TestContext.Current.CancellationToken);

        Assert.Equal(existing.Id, first.Id);
        Assert.Equal(existing.Id, second.Id);
        Assert.Equal("Failed", first.Status);
        Assert.Equal(first.FailureCode, second.FailureCode);
        Assert.Equal("PAYMENT_DECLINED", second.FailureCode);
        Assert.Equal("Tài khoản không đủ số dư.", second.FailureReason);
        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);
        _trip.VerifyNoOtherCalls();
        decision.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_ExistingFailedDifferentPayload_ShouldReject()
    {
        var (request, _) = NewRequest();
        var existing = Payment.Create(
            request.TripId, request.Amount, request.IdempotencyKey,
            request.PayerAccount, request.PayeeAccount);
        existing.MarkFailed("PAYMENT_DECLINED", "Tài khoản không đủ số dư.");
        _repo.Setup(x => x.GetByIdempotencyKeyAsync(
                request.IdempotencyKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var different = request with { Amount = request.Amount + 1m };
        await Assert.ThrowsAsync<PaymentCommandRejectedException>(() =>
            _service.ProcessPaymentCommandAsync(
                different, TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);
        _trip.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ProcessCommand_DecisionThrows_ShouldNotPersistOrSettle()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);
        var decision = new Mock<IPaymentDecisionService>();
        decision.Setup(x => x.DecideAsync(
                It.IsAny<TripSnapshot>(),
                It.IsAny<CreatePaymentRequest>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Temporary decision failure"));
        var service = new PaymentApplicationService(
            _repo.Object, _trip.Object, decision.Object);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            service.ProcessPaymentCommandAsync(
                request, TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.AddLedgerEntriesAsync(
            It.IsAny<IEnumerable<LedgerEntry>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessCommand_InvalidDeclineDecision_ShouldNotPersist()
    {
        var (request, snapshot) = NewRequest();
        _trip.Setup(x => x.GetByIdAsync(
                request.TripId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);
        var decision = new Mock<IPaymentDecisionService>();
        decision.Setup(x => x.DecideAsync(
                It.IsAny<TripSnapshot>(),
                It.IsAny<CreatePaymentRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PaymentDecision(false, "UNRECOGNIZED", "Unknown reason"));
        var service = new PaymentApplicationService(
            _repo.Object, _trip.Object, decision.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ProcessPaymentCommandAsync(
                request, TestContext.Current.CancellationToken));

        _repo.Verify(x => x.AddAsync(
            It.IsAny<Payment>(), It.IsAny<CancellationToken>()), Times.Never);
        _repo.Verify(x => x.SaveChangesAsync(
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
