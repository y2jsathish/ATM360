namespace Atm360.Ej;

public enum EjPlanOutcome { Ok, NotFound, TooLarge, TooManyBatches }

/// <summary>What a download would return, worked out from metadata only: nothing is decrypted to make a plan.</summary>
public sealed record EjDownloadPlan(EjPlanOutcome Outcome, IReadOnlyList<EjStoredBatch> Batches, long Bytes, IReadOnlyList<(long From, long To)> Gaps, bool AllMasked);

/// <summary>
/// Reads stored journal back for an authorised download. <see cref="PlanAsync"/> uses metadata only so the access can be audited before any content is opened;
/// <see cref="Read"/> then decrypts every batch and checks it against the SHA-256 recorded at ingest. A missing, tampered or mismatched batch fails the whole read.
/// </summary>
public sealed class EjContentReader(EncryptedBlobStore blobs, IEjBatchIndex index)
{
    public const int MaxBatches = 5000;

    public async Task<EjDownloadPlan> PlanAsync(string terminalId, EjSource source, long fromSequence, long toSequence, long maxBytes, CancellationToken ct)
    {
        var list = await index.ListAsync(terminalId, source, fromSequence, toSequence, MaxBatches + 1, ct);
        if (list.Count == 0) { return new(EjPlanOutcome.NotFound, [], 0, [], false); }
        if (list.Count > MaxBatches) { return new(EjPlanOutcome.TooManyBatches, [], 0, [], false); }
        var gaps = new List<(long, long)>();
        for (var i = 1; i < list.Count; i++)
        {
            if (list[i].Sequence != list[i - 1].Sequence + 1) { gaps.Add((list[i - 1].Sequence + 1, list[i].Sequence - 1)); }
        }

        var bytes = list.Sum(b => Math.Max(0, b.EndOffset - b.StartOffset));
        return new(bytes > maxBytes ? EjPlanOutcome.TooLarge : EjPlanOutcome.Ok, list, bytes, gaps, list.All(b => b.Masked));
    }

    /// <summary>The batches joined in sequence order, or null if any one cannot be opened and verified. Never throws on bad content and never logs it.</summary>
    public byte[]? Read(EjDownloadPlan plan, long maxBytes)
    {
        using var ms = new MemoryStream();
        foreach (var b in plan.Batches)
        {
            var data = blobs.Read(b.BlobId);
            if (data is null || !string.Equals(Hashing.Sha256(data), b.Sha256, StringComparison.OrdinalIgnoreCase)) { return null; }
            if (ms.Length + data.Length > maxBytes) { return null; }
            ms.Write(data);
        }

        return ms.ToArray();
    }
}
