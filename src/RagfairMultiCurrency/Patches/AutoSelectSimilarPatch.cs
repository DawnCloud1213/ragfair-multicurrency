using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Ragfair;

namespace RagfairMultiCurrency.Patches
{
    /// <summary>
    /// Makes the "auto select similar items" toggle take effect immediately and, since v0.6.0,
    /// lets the player choose several different kinds and expand every one of them at once.
    ///
    /// Vanilla facts this relies on:
    ///   AddOfferWindow.AutoSelectSimilarChanged(bool) only stores the flag. The real work is
    ///   RagfairNewOfferContext.SelectItem(Item), which reads the flag, scans
    ///   item.Parent.Container.Items for Item.Compare(item) matches that
    ///   RagFair.CanBeSelectedAtRagfair accepts, and caps the count by
    ///   MaxAvailableCellsSize / item.CalculateCellSize().Area.
    ///   In the non-auto branch SelectItem clears the whole list as soon as the clicked item is
    ///   not Compare-equal to SelectedItem, so vanilla can never hold two different kinds.
    ///
    /// v0.5.0 path (kept for General.MultiKindAutoSelect = false):
    ///   tick   -> ClearSelectedList() then SelectItem(last anchor), i.e. one kind only.
    ///   untick -> shrink to the last clicked anchor.
    ///
    /// v0.6.0 path (default):
    ///   - with the toggle OFF, clicking a new kind ADDS it instead of clearing the old ones;
    ///     clicking a selected item still deselects just that item (vanilla branch).
    ///   - ticking "auto select similar" snapshots the current selection as the seed list and
    ///     expands every kind in it with the same filters/ordering/capacity as vanilla.
    ///   - with the toggle ON, clicking another kind merges that kind's similar items into the
    ///     existing selection instead of wiping it.
    ///   - unticking restores exactly the seed set the player picked by hand (every kind kept).
    ///   - a fresh RagfairNewOfferContext clears every piece of state (new window session).
    /// </summary>
    internal static class AutoSelectSimilarPatch
    {
        private const string Prefix = "[RMC] ";

        // ---------------------------------------------------------------- shared state

        // The context the state below belongs to. AddOfferWindow builds a fresh
        // RagfairNewOfferContext in every Show(), so a different instance means a fresh session.
        private static RagfairNewOfferContext _boundContext;

        // v0.5.0 single-anchor path.
        private static Item _lastAnchor;

        // v0.6.0: items the player picked by hand (one per chosen kind, plus extra individual
        // copies). Unticking "auto select similar" restores exactly this set.
        private static readonly List<Item> _seedItems = new List<Item>();

        private static readonly FieldInfo ItemControllerField = typeof(RagfairNewOfferContext).GetField(
            "_itemController",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        // ---------------------------------------------------------------- patch 1: the toggle

        private static void TogglePostfix(AddOfferWindow __instance, bool value)
        {
            try
            {
                if (!MultiCurrencyPlugin.InstantAutoSelectSimilar.Value)
                {
                    return;
                }

                RagfairNewOfferContext context = GetOfferContext(__instance);
                if (context == null)
                {
                    return;
                }

                BindContext(context);

                if (MultiCurrencyPlugin.MultiKindAutoSelect.Value)
                {
                    if (value)
                    {
                        ApplyMultiKindAutoSelect(context);
                    }
                    else
                    {
                        RestoreSeedSelection(context);
                    }

                    return;
                }

                // v0.5.0 single-anchor behaviour.
                if (value)
                {
                    ApplyAutoSelect(context);
                }
                else
                {
                    ShrinkToAnchor(context);
                }
            }
            catch (Exception ex)
            {
                LogError("auto select toggle failed: " + ex);
            }
        }

        // ---------------------------------------------------------------- v0.6.0 multi-kind path

        private static void ApplyMultiKindAutoSelect(RagfairNewOfferContext context)
        {
            _seedItems.Clear();
            foreach (Item item in context.SelectedItems)
            {
                if (item != null)
                {
                    _seedItems.Add(item);
                }
            }

            if (_seedItems.Count == 0)
            {
                // Nothing selected yet: there is no seed to expand from.
                return;
            }

            int before = context.SelectedItems.Count;
            ExpandKinds(context, _seedItems);

            if (MultiCurrencyPlugin.LogPrices.Value)
            {
                LogInfo(
                    "auto select applied (multi-kind); kinds=" + CountKinds(_seedItems) +
                    " seeds=" + _seedItems.Count + " before=" + before +
                    " selected=" + context.SelectedItems.Count);
            }
        }

        /// <summary>
        /// Expands every distinct kind represented by anchors. The scan mirrors the vanilla
        /// auto-select branch: same container, Item.Compare, RagFair.CanBeSelectedAtRagfair,
        /// already-selected first / anchor next / rest last. Capacity is the same total cell
        /// budget (MaxAvailableCellsSize) the vanilla count clamp is derived from, now shared
        /// across all kinds so a multi-kind expansion cannot silently exceed the cap.
        /// Never clears anything: existing seeds stay selected.
        /// </summary>
        private static void ExpandKinds(RagfairNewOfferContext context, List<Item> anchors)
        {
            long budget = context.MaxAvailableCellsSize;
            long used = TotalCellArea(context.SelectedItems);
            List<Item> processed = new List<Item>();

            for (int i = 0; i < anchors.Count; i++)
            {
                Item anchor = anchors[i];
                if (anchor == null || anchor.Parent == null)
                {
                    continue;
                }

                if (KindAlreadyProcessed(processed, anchor))
                {
                    continue;
                }

                processed.Add(anchor);

                List<Item> candidates = CollectCandidates(context, anchor);
                if (candidates.Count == 0)
                {
                    continue;
                }

                List<Item> ordered = candidates
                    .OrderBy(delegate(Item candidate) { return SelectionRank(context, candidate, anchor); })
                    .ToList();

                for (int j = 0; j < ordered.Count; j++)
                {
                    Item candidate = ordered[j];
                    if (ContainsReference(context.SelectedItems, candidate))
                    {
                        continue;
                    }

                    int area = CellArea(candidate);
                    if (area <= 0)
                    {
                        continue;
                    }

                    if (used + area > budget)
                    {
                        // Same as vanilla's count clamp: stop filling this kind when full.
                        break;
                    }

                    context.AddToSelection(candidate);
                    used += area;
                }
            }

            context.UpdateTakenSpace();
        }

        /// <summary>
        /// Untick: drop every auto-added item and put back exactly the items the player picked
        /// by hand (all chosen kinds stay). Called after the vanilla toggle already set the flag
        /// to false.
        /// </summary>
        private static void RestoreSeedSelection(RagfairNewOfferContext context)
        {
            PruneSeeds(context);
            if (_seedItems.Count == 0)
            {
                // Nothing was hand-picked: leave the selection untouched, like vanilla.
                return;
            }

            List<Item> current = Snapshot(context.SelectedItems);
            int removed = 0;
            for (int i = 0; i < current.Count; i++)
            {
                Item item = current[i];
                if (!ContainsReference(_seedItems, item))
                {
                    context.DeselectItem(item);
                    removed++;
                }
            }

            // Seeds were never removed while expanding, but make the restore idempotent.
            for (int i = 0; i < _seedItems.Count; i++)
            {
                Item seed = _seedItems[i];
                if (!ContainsReference(context.SelectedItems, seed))
                {
                    context.AddToSelection(seed);
                }
            }

            context.UpdateTakenSpace();

            if (MultiCurrencyPlugin.LogPrices.Value)
            {
                LogInfo(
                    "auto select released (multi-kind); seeds=" + _seedItems.Count +
                    " kinds=" + CountKinds(_seedItems) + " removed=" + removed +
                    " selected=" + context.SelectedItems.Count);
            }
        }

        // ---------------------------------------------------------------- patch 2: SelectItem prefix

        /// <summary>
        /// True (run vanilla) for: feature off, null item, ineligible item (vanilla shows its
        /// own warning then returns before clearing), or an already-selected item (vanilla
        /// DeselectItem is exactly what we want). False when the v0.6.0 branch above already
        /// performed the selection change.
        /// </summary>
        private static bool SelectItemPrefix(RagfairNewOfferContext __instance, Item selectedItem)
        {
            try
            {
                if (__instance == null || selectedItem == null)
                {
                    return true;
                }

                if (!MultiCurrencyPlugin.InstantAutoSelectSimilar.Value ||
                    !MultiCurrencyPlugin.MultiKindAutoSelect.Value)
                {
                    return true;
                }

                BindContext(__instance);
                PruneSeeds(__instance);

                if (ContainsReference(__instance.SelectedItems, selectedItem))
                {
                    // Vanilla will run DeselectItem(selectedItem) and return. Forget the seed
                    // too, so a later untick does not bring back an item the player deselected.
                    RemoveSeed(selectedItem);
                    return true;
                }

                if (!CanBeSelectedAtRagfair(__instance, selectedItem))
                {
                    // Let vanilla emit the original "cannot sell this item" warning. It returns
                    // before touching the selection, so previously ticked kinds survive.
                    return true;
                }

                if (__instance.AutoSelectSimilar)
                {
                    AddSeed(selectedItem);
                    ExpandKinds(__instance, new List<Item> { selectedItem });
                }
                else
                {
                    // v0.6.0: ticking different kinds accumulates. Vanilla would call
                    // ClearSelectedList() here as soon as Compare(SelectedItem, item) is false.
                    __instance.AddToSelection(selectedItem);
                    __instance.UpdateTakenSpace();
                }

                return false;
            }
            catch (Exception ex)
            {
                LogError("multi-kind select prefix failed: " + ex);
                return true;
            }
        }

        // ---------------------------------------------------------------- v0.5.0 single-anchor path

        private static void ApplyAutoSelect(RagfairNewOfferContext context)
        {
            Item anchor = context.SelectedItem;
            if (anchor == null)
            {
                // Nothing selected yet: there is no anchor to expand from, so stay quiet.
                return;
            }

            _lastAnchor = anchor;

            // Vanilla clears the list itself inside SelectItem's auto-select branch, but the
            // "already selected" early-return fires before that branch is reached, so clear first.
            context.ClearSelectedList();

            // Re-selecting the anchor makes vanilla run its own similar-item scan
            // (same container, Item.Compare, CanBeSelectedAtRagfair, clamped to capacity).
            context.SelectItem(anchor);

            if (MultiCurrencyPlugin.LogPrices.Value)
            {
                LogInfo(
                    "auto select applied; item=\"" + Describe(anchor) + "\" selected=" +
                    context.SelectedItems.Count);
            }
        }

        private static void ShrinkToAnchor(RagfairNewOfferContext context)
        {
            Item anchor = _lastAnchor;
            if (anchor == null)
            {
                // No click recorded for this window yet: leave the selection untouched, which is
                // exactly what vanilla does when the box is unticked.
                return;
            }

            if (context.SelectedItems.Count <= 1 && ContainsReference(context.SelectedItems, anchor))
            {
                return;
            }

            // Snapshot first: DeselectItem raises OnItemSelectionChanged, which can mutate
            // the live collection while it is being enumerated.
            List<Item> current = Snapshot(context.SelectedItems);

            int removed = 0;
            for (int i = 0; i < current.Count; i++)
            {
                Item item = current[i];
                if (item == null || ReferenceEquals(item, anchor))
                {
                    continue;
                }

                context.DeselectItem(item);
                removed++;
            }

            if (MultiCurrencyPlugin.LogPrices.Value)
            {
                LogInfo(
                    "auto select released; kept=\"" + Describe(anchor) + "\" removed=" + removed +
                    " selected=" + context.SelectedItems.Count);
            }
        }

        private static void SelectItemPostfix(Item selectedItem)
        {
            try
            {
                if (!MultiCurrencyPlugin.InstantAutoSelectSimilar.Value)
                {
                    return;
                }

                if (MultiCurrencyPlugin.MultiKindAutoSelect.Value)
                {
                    // The v0.6.0 prefix owns its own state; _lastAnchor is only for the old path.
                    return;
                }

                if (selectedItem != null)
                {
                    _lastAnchor = selectedItem;
                }
            }
            catch (Exception ex)
            {
                LogError("anchor tracking failed: " + ex);
            }
        }

        // ---------------------------------------------------------------- helpers

        internal static void Reset()
        {
            _lastAnchor = null;
            _seedItems.Clear();
        }

        private static void BindContext(RagfairNewOfferContext context)
        {
            if (ReferenceEquals(context, _boundContext))
            {
                return;
            }

            // The window keeps its state across sessions, but a fresh Show() builds a new
            // context. Drop stale anchors/seeds so nothing from the previous session leaks in.
            _boundContext = context;
            _lastAnchor = null;
            _seedItems.Clear();
        }

        private static RagfairNewOfferContext GetOfferContext(AddOfferWindow window)
        {
            if (window == null)
            {
                return null;
            }

            FieldInfo field = typeof(AddOfferWindow).GetField(
                "_offerContext",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            if (field == null)
            {
                return null;
            }

            return field.GetValue(window) as RagfairNewOfferContext;
        }

        private static ItemController GetItemController(RagfairNewOfferContext context)
        {
            if (context == null || ItemControllerField == null)
            {
                return null;
            }

            return ItemControllerField.GetValue(context) as ItemController;
        }

        private static bool CanBeSelectedAtRagfair(RagfairNewOfferContext context, Item item)
        {
            string error;
            return RagFair.CanBeSelectedAtRagfair(item, GetItemController(context), out error);
        }

        private static List<Item> CollectCandidates(RagfairNewOfferContext context, Item anchor)
        {
            List<Item> result = new List<Item>();
            if (anchor == null || anchor.Parent == null)
            {
                return result;
            }

            ItemController controller = GetItemController(context);
            foreach (Item item in anchor.Parent.Container.Items)
            {
                if (item == null)
                {
                    continue;
                }

                bool sameKind;
                try
                {
                    sameKind = item.Compare(anchor);
                }
                catch (Exception)
                {
                    sameKind = false;
                }

                if (!sameKind)
                {
                    continue;
                }

                string error;
                bool canSelect;
                try
                {
                    canSelect = RagFair.CanBeSelectedAtRagfair(item, controller, out error);
                }
                catch (Exception)
                {
                    canSelect = false;
                }

                if (canSelect)
                {
                    result.Add(item);
                }
            }

            return result;
        }

        private static int SelectionRank(RagfairNewOfferContext context, Item candidate, Item anchor)
        {
            if (ContainsReference(context.SelectedItems, candidate))
            {
                return 0;
            }

            return ReferenceEquals(candidate, anchor) ? 1 : 2;
        }

        private static bool KindAlreadyProcessed(List<Item> processed, Item anchor)
        {
            for (int i = 0; i < processed.Count; i++)
            {
                Item rep = processed[i];
                if (rep == null || anchor == null || rep.Parent == null || anchor.Parent == null)
                {
                    continue;
                }

                if (ReferenceEquals(rep.Parent.Container, anchor.Parent.Container) && rep.Compare(anchor))
                {
                    return true;
                }
            }

            return false;
        }

        private static int CountKinds(List<Item> items)
        {
            List<Item> reps = new List<Item>();
            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null)
                {
                    continue;
                }

                bool known = false;
                for (int j = 0; j < reps.Count; j++)
                {
                    if (reps[j].Compare(item))
                    {
                        known = true;
                        break;
                    }
                }

                if (!known)
                {
                    reps.Add(item);
                }
            }

            return reps.Count;
        }

        private static int CellArea(Item item)
        {
            if (item == null)
            {
                return 0;
            }

            IntVec2 size = item.CalculateCellSize();
            return size.X * size.Y;
        }

        private static long TotalCellArea(IReadOnlyCollection<Item> items)
        {
            long total = 0;
            foreach (Item item in items)
            {
                total += CellArea(item);
            }

            return total;
        }

        private static List<Item> Snapshot(IReadOnlyCollection<Item> items)
        {
            List<Item> copy = new List<Item>();
            foreach (Item item in items)
            {
                copy.Add(item);
            }

            return copy;
        }

        private static void AddSeed(Item item)
        {
            if (item != null && !ContainsReference(_seedItems, item))
            {
                _seedItems.Add(item);
            }
        }

        private static void RemoveSeed(Item item)
        {
            for (int i = _seedItems.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_seedItems[i], item))
                {
                    _seedItems.RemoveAt(i);
                }
            }
        }

        private static void PruneSeeds(RagfairNewOfferContext context)
        {
            for (int i = _seedItems.Count - 1; i >= 0; i--)
            {
                if (!ContainsReference(context.SelectedItems, _seedItems[i]))
                {
                    _seedItems.RemoveAt(i);
                }
            }
        }

        private static bool ContainsReference(IReadOnlyCollection<Item> items, Item target)
        {
            foreach (Item item in items)
            {
                if (ReferenceEquals(item, target))
                {
                    return true;
                }
            }

            return false;
        }

        private static string Describe(Item item)
        {
            if (item == null)
            {
                return "<null>";
            }

            string name = item.Name;
            return string.IsNullOrEmpty(name) ? item.StringTemplateId : name;
        }

        private static void LogInfo(string message)
        {
            if (MultiCurrencyPlugin.Log != null)
            {
                MultiCurrencyPlugin.Log.LogInfo(Prefix + message);
            }
        }

        private static void LogError(string message)
        {
            if (MultiCurrencyPlugin.Log != null)
            {
                MultiCurrencyPlugin.Log.LogError(Prefix + message);
            }
        }
    }
}
