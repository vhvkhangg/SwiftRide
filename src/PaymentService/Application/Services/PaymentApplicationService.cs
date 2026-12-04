using SwiftRide.PaymentService.Application.DTOs;
using SwiftRide.PaymentService.Application.Integrations;
using SwiftRide.PaymentService.Domain.Entities;
using SwiftRide.PaymentService.Domain.Enums;
using SwiftRide.PaymentService.Domain.Repositories;
using SwiftRide.PaymentService.Application.Exceptions;
using SwiftRide.PaymentService.Domain.Exceptions;

namespace SwiftRide.PaymentService.Application.Services;

public sealed class PaymentApplicationService : IPaymentApplicationService
{
    private readonly IPaymentRepository _payments;
    private readonly ITripServiceClient _trips;
    private readonly IPaymentDecisionService _decision;

    public PaymentApplicationService(
        IPaymentRepository payments,
        ITripServiceClient trips,
        IPaymentDecisionService decision)
    {
        _payments = payments;
        _trips = trips;
        _decision = decision;
    }

    public async Task<PaymentResponse> ProcessPaymentCommandAsync(
        CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);

        var existing = await _payments.GetByIdempotencyKeyAsync(
            request.IdempotencyKey,
            cancellationToken
        );

        if (existing is not null)
        {
            if (!HasSamePayload(existing, request))
            {
                throw new PaymentCommandRejectedException(
                    "IdempotencyKey đã được sử dụng cho payload khác.");
            }

            if (existing.Status is PaymentStatus.Succeeded or PaymentStatus.Failed)
            {
                return PaymentResponse.From(existing);
            }

            throw new PaymentCommandRejectedException(
                    $"Không thể xử lý lại Payment ở trạng thái '{existing.Status}'.");
        }

        var settled = await _payments.GetSettledByTripIdAsync(request.TripId, cancellationToken);

        if (settled is not null)
        {
            throw new PaymentCommandRejectedException(
                "Trip đã có Payment Succeeded hoặc Refunded. " +
                "Không thể thanh toán bằng IdempotencyKey khác.");
        }

        var trip = await _trips.GetByIdAsync(
            request.TripId,
            cancellationToken);

        if (trip is null)
        {
            throw new PaymentCommandRejectedException(
                "Không tìm thấy Trip cần thanh toán.");
        }

        try
        {
            ValidateTrip(trip, request);
        }
        catch (InvalidOperationException ex)
        {
            throw new PaymentCommandRejectedException(ex.Message);
        }

        var decision = await _decision.DecideAsync(
            trip,
            request,
            cancellationToken
        );

        if (!decision.Approved)
        {
            if (decision.FailureCode != "PAYMENT_DECLINED" ||
                string.IsNullOrWhiteSpace(decision.FailureReason))
            {
                throw new InvalidOperationException(
                    "Payment decision không hợp lệ.");
            }

            var failed = Payment.Create(
                request.TripId,
                request.Amount,
                request.IdempotencyKey,
                request.PayerAccount,
                request.PayeeAccount,
                request.PaymentMethod
            );

            failed.MarkFailed(decision.FailureCode, decision.FailureReason);

            failed = await PersistPaymentAsync(
                failed,
                Array.Empty<LedgerEntry>(),
                request,
                cancellationToken);

            return PaymentResponse.From(failed);
        }

        var payment = await StoreNewPaymentAsync(request, cancellationToken);

        return PaymentResponse.From(payment);
    }

    public async Task<PaymentResponse?> GetPaymentByIdAsync(
        Guid paymentId, CancellationToken cancellationToken = default)
    {
        var p = await _payments.GetByIdAsync(paymentId, cancellationToken);
        return p is null ? null : PaymentResponse.From(p);
    }

    public async Task<PaymentResponse?> GetPaymentByTripIdAsync(
        Guid tripId,
        CancellationToken cancellationToken = default)
    {
        if (tripId == Guid.Empty)
        {
            throw new ArgumentException(
                "TripId không được để trống.",
                nameof(tripId));
        }

        var canonicalKey = $"trip-{tripId:N}-payment-v1";

        var payment = await _payments.GetByIdempotencyKeyAsync(
            canonicalKey,
            cancellationToken);

        if (payment is null)
        {
            return null;
        }

        if (payment.TripId != tripId)
        {
            throw new InvalidOperationException(
                "Payment có IdempotencyKey không khớp Trip.");
        }

        return PaymentResponse.From(payment);
    }

    public async Task<RefundPaymentResponse> RefundPaymentAsync(
        Guid paymentId, CancellationToken cancellationToken = default)
    {
        var payment = await _payments.GetByIdAsync(paymentId, cancellationToken)
            ?? throw new KeyNotFoundException($"Không tìm thấy Payment '{paymentId}'.");
        if (payment.Status != PaymentStatus.Succeeded)
            throw new InvalidOperationException("Chỉ refund Payment Succeeded.");

        var original = await _payments.GetLedgerEntriesByPaymentIdAsync(
            paymentId, cancellationToken);
        var validOriginalLedger =
            original.Count == 2 &&
            original.Any(x =>
                x.Type == LedgerEntryType.Debit &&
                x.Account == payment.PayerAccount &&
                x.Amount == payment.Amount) &&
            original.Any(x =>
                x.Type == LedgerEntryType.Credit &&
                x.Account == payment.PayeeAccount &&
                x.Amount == payment.Amount);

        if (!validOriginalLedger)
        {
            throw new InvalidOperationException(
                "Ledger gốc không hợp lệ. " +
                "Không thể thực hiện refund.");
        }

        payment.Refund();
        var reversal = original.Select(x => LedgerEntry.Create(payment.Id,
            x.Type == LedgerEntryType.Debit ? LedgerEntryType.Credit : LedgerEntryType.Debit,
            x.Account, x.Amount)).ToArray();
        await _payments.AddLedgerEntriesAsync(reversal, cancellationToken);
        await _payments.SaveChangesAsync(cancellationToken);
        return RefundPaymentResponse.From(payment);
    }

    private async Task<Payment> StoreNewPaymentAsync(
        CreatePaymentRequest request,
        CancellationToken ct)
    {
        var payment = Payment.Create(
            request.TripId,
            request.Amount,
            request.IdempotencyKey,
            request.PayerAccount,
            request.PayeeAccount,
            request.PaymentMethod
        );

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

        payment.MarkSucceeded();

        return await PersistPaymentAsync(payment, entries, request, ct);
    }

    private async Task<Payment> PersistPaymentAsync(
        Payment payment,
        IReadOnlyCollection<LedgerEntry> ledgerEntries,
        CreatePaymentRequest request,
        CancellationToken ct)
    {
        try
        {
            await _payments.AddAsync(payment, ct);
            if (ledgerEntries.Count > 0)
                await _payments.AddLedgerEntriesAsync(ledgerEntries, ct);
            await _payments.SaveChangesAsync(ct);
            return payment;
        }
        catch (DuplicateIdempotencyKeyException)
        {
            return await GetConcurrentIdempotentResultAsync(request, ct);
        }
        catch (TripAlreadyPaidException)
        {
            var existing = await _payments.GetByIdempotencyKeyAsync(request.IdempotencyKey, ct);
            if (existing is not null)
                return ValidateIdempotentResult(existing, request);

            throw new PaymentCommandRejectedException(
                "Trip đã có Payment Succeeded hoặc Refunded. " +
                "Không thể thanh toán bằng IdempotencyKey khác.");
        }
    }

    private async Task<Payment> GetConcurrentIdempotentResultAsync(
        CreatePaymentRequest request,
        CancellationToken ct)
    {
        var existing = await _payments.GetByIdempotencyKeyAsync(request.IdempotencyKey, ct);
        if (existing is null)
        {
            throw new InvalidOperationException(
                "Không tìm thấy Payment đã thắng cuộc đua idempotency.");
        }

        return ValidateIdempotentResult(existing, request);
    }

    private static Payment ValidateIdempotentResult(
        Payment existing,
        CreatePaymentRequest request)
    {
        if (!HasSamePayload(existing, request))
        {
            throw new PaymentCommandRejectedException(
                "IdempotencyKey đã được sử dụng cho payload khác.");
        }

        if (existing.Status is not (PaymentStatus.Succeeded or PaymentStatus.Failed))
        {
            throw new PaymentCommandRejectedException(
                $"Không thể xử lý lại Payment ở trạng thái '{existing.Status}'.");
        }

        return existing;
    }

    private static bool HasSamePayload(
        Payment payment,
        CreatePaymentRequest request
    )
    {
        return payment.TripId == request.TripId &&
        payment.Amount == request.Amount &&
        payment.PaymentMethod == request.PaymentMethod &&
        string.Equals(
            payment.PayerAccount,
            request.PayerAccount,
            StringComparison.Ordinal) &&
        string.Equals(
            payment.PayeeAccount,
            request.PayeeAccount,
            StringComparison.Ordinal);
    }

    private static void ValidateTrip(
        TripSnapshot trip,
        CreatePaymentRequest request
    )
    {
        if (trip.Id != request.TripId)
        {
            throw new InvalidOperationException(
                "TripService trả về TripId không khớp.");
        }

        if (trip.Status != TripStatusCode.PaymentPending)
        {
            throw new InvalidOperationException(
                $"Trip chưa cho phép thanh toán: '{trip.Status}'.");
        }

        if (trip.RiderId == Guid.Empty ||
            trip.DriverId is null ||
            trip.DriverId == Guid.Empty)
        {
            throw new InvalidOperationException(
                "Trip thiếu RiderId hoặc DriverId hợp lệ.");
        }

        if (trip.FareEstimate is null ||
            trip.FareEstimate <= 0)
        {
            throw new InvalidOperationException(
                "Trip chưa có giá tiền hợp lệ.");
        }

        if (request.Amount != trip.FareEstimate.Value)
        {
            throw new InvalidOperationException(
                "Số tiền khác với giá của Trip.");
        }

        var payer = $"rider-{trip.RiderId:D}";
        var payee = $"driver-{trip.DriverId.Value:D}";

        if (!string.Equals(
                request.PayerAccount,
                payer,
                StringComparison.Ordinal) ||
            !string.Equals(
                request.PayeeAccount,
                payee,
                StringComparison.Ordinal)
        )
        {
            throw new InvalidOperationException(
                "Tài khoản thanh toán không khớp Trip.");
        }
    }

    private static void ValidateRequest(
    CreatePaymentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.TripId == Guid.Empty)
        {
            throw new ArgumentException(
                "ID chuyến đi không được để trống.");
        }

        if (request.Amount <= 0 ||
            decimal.Round(request.Amount, 2) != request.Amount)
        {
            throw new ArgumentException(
                "Số tiền không hợp lệ.");
        }

        ValidateText(
            request.IdempotencyKey,
            nameof(request.IdempotencyKey));

        ValidateText(
            request.PayerAccount,
            nameof(request.PayerAccount));

        ValidateText(
            request.PayeeAccount,
            nameof(request.PayeeAccount));
    }

    private static void ValidateText(
        string? value,
        string field)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > 128)
        {
            throw new ArgumentException(
                $"{field} phải có từ 1 đến 128 ký tự.");
        }
    }
}
