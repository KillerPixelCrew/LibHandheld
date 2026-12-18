namespace LibHandheld.Families.Acer;

/// <summary>The JieLi engine's answer for one flash.</summary>
/// <param name="Dispatched">Whether writing could have started.</param>
/// <param name="Result">The engine's code; 0 is success.</param>
/// <param name="Detail">A user-readable explanation.</param>
internal sealed record JieLiFlashResult(bool Dispatched, int Result, string Detail);
