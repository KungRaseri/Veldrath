namespace RealmEngine.Shared.Models;

/// <summary>
/// An item a quest grants when it is turned in, projected from the content catalog's reward rows.
/// </summary>
/// <remarks>
/// The catalog authors rewards as a mixed list of <c>item</c>, <c>gold</c>, <c>xp</c> and <c>reputation</c> rows.
/// Only the <c>item</c> rows land here: gold and experience are read from <see cref="Quest.GoldReward"/> and
/// <see cref="Quest.XpReward"/> so a quest that carries both a stat and a row is never paid twice, and reputation
/// is not paid by any runtime path at all.
/// </remarks>
/// <param name="ItemRef">The bare item slug the character's bag is keyed by, e.g. <c>health-potion</c>.</param>
/// <param name="Quantity">How many copies the quest grants; always at least one.</param>
public sealed record QuestItemReward(string ItemRef, int Quantity);
