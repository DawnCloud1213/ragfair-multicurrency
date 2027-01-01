using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.DragAndDrop;
using EFT.UI.Ragfair;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace RagfairMultiCurrency.Patches
{
    /// <summary>
    /// v0.8.0 master/detail grouped offers.
    /// A read-only pending-cards strip sits between the fee row and the submit button.
    /// Clicking a card makes that kind the active item: the vanilla quote area (preview,
    /// market price rows, three currency RequirementViews) is switched to that kind.
    /// Every kind has its own currency + unit price, retained while switching.
    /// Submitting is hard-gated: active-offer quota = MaxOffersCount - MyOffersCount,
    /// and if the pending kinds do not fit, NOTHING is sent.
    /// </summary>
    internal static class GroupedQuotesPatch
    {
        private const string PanelName = "RMC_PendingGroupsPanel";
        private const int MaxPrice = 100000000;
        private const string Prefix = "[RMC] ";
        private const int Columns = 3;
        private const float PanelHeight = 104f; // initial height; then fitted up to the submit button (v0.8.2)
        private const float HeaderHeight = 19f;
        private const float ViewportPadding = 3f;
        private const float CardGap = 6f;
        private const float CardHeight = 58f;
        private const float RowHeight = 62f;

        private sealed class GroupEntry
        {
            public Item Representative;
            public readonly List<Item> Items = new List<Item>();
            public int Quantity;
            public ECurrencyType Currency = ECurrencyType.RUB;
            public int Price;
            public GameObject Card;
            public Image CardBackground;
            public Outline CardOutline;
            public TextMeshProUGUI PriceTag;
        }

        private sealed class GroupPayload
        {
            public GroupEntry Entry;
            public string[] ItemIds;
            public BarterTemplate[] Requirements;
        }

        private sealed class GroupSendState
        {
            public Dictionary<Item, ItemAddress> AddressByItem;
            public InventoryController Controller;
        }

        private static AddOfferWindow _window;
        private static bool _shown;
        private static string _lastSignature = string.Empty;
        private static readonly List<GroupEntry> _groups = new List<GroupEntry>();
        private static GroupEntry _active;
        private static RectTransform _panelRoot;
        private static RectTransform _panelViewport;
        private static ScrollRect _scroll;
        private static TextMeshProUGUI _quotaLabel;
        private static bool _loadingGroup;
        private static string _notice = string.Empty;
        private static float _noticeUntil;
        private static List<Item> _carrySelected;
        private static bool _carryPending;
        private static bool _skipNextSync;

        private static void Log(string text)
        {
            if (MultiCurrencyPlugin.Log != null) MultiCurrencyPlugin.Log.LogInfo(Prefix + text);
        }

        private static void LogError(string text)
        {
            if (MultiCurrencyPlugin.Log != null) MultiCurrencyPlugin.Log.LogError(Prefix + text);
        }

        private static T GetField<T>(object instance, string name) where T : class
        {
            if (instance == null) return null;
            FieldInfo field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(instance) as T;
        }

        // ---------------------------------------------------------------- Harmony hooks

        /// <summary>
        /// Opening a container from the item context menu re-enters ItemUiContext.ShowAddOfferWindow
        /// -> AddOfferWindow.Show(...), which builds a brand-new RagfairNewOfferContext and clears
        /// the native selection.  A re-show of an already armed window must not throw away the
        /// pending groups: snapshot them here, before Show replaces the context.
        /// </summary>
        private static void ShowPrefix(AddOfferWindow __instance, Item itemToSelect)
        {
            try
            {
                MarketPricesPanelPatch.LiveInvalidateWindow(__instance);
                bool sameWindow = ReferenceEquals(__instance, _window);
                // ANY Show(...) call starts a brand-new offer session with a new offer context.
                // Do NOT carry the previous session's SelectedItems: a right-click "add offer" from
                // the stash also passes itemToSelect != null (just like the old container path), and
                // items sold in the previous session have no Parent (crashes SubmitGrouped).
                _carryPending = false;
                _carrySelected = null;
                _skipNextSync = false;
                Log("show fresh: itemToSelect=" + (itemToSelect == null ? "<null>" : itemToSelect.TemplateId.ToString())
                    + " sameWindow=" + sameWindow + " shown=" + _shown + " (previous pending groups discarded)");
            }
            catch (Exception ex) { LogError("show fresh reset failed: " + ex); }
        }

        private static void ShowPostfix(AddOfferWindow __instance)
        {
            try
            {
                _window = __instance;
                _shown = true;
                _notice = string.Empty;
                _carryPending = false;
                _carrySelected = null;

                // A fresh session: never inherit the old pending groups/cards.
                _lastSignature = string.Empty;
                _active = null;
                _groups.Clear();
                DestroyPanel();
                Log("grouped master-detail armed");
            }
            catch (Exception ex) { LogError("grouped show failed: " + ex); }
        }

        private static void ClosePrefix(AddOfferWindow __instance)
        {
            try
            {
                MarketPricesPanelPatch.LiveInvalidateWindow(__instance);
                if (!ReferenceEquals(__instance, _window)) return;
                _shown = false;
                _lastSignature = string.Empty;
                _active = null;
                _groups.Clear();
                _carryPending = false;
                _carrySelected = null;
                _skipNextSync = false;
                DestroyPanel();
                Log("grouped close: cleared pending state");
            }
            catch (Exception ex) { LogError("grouped close failed: " + ex); }
        }

        private static void UpdatePostfix(AddOfferWindow __instance)
        {
            try
            {
                MarketPricesPanelPatch.PumpLivePrices(__instance);
                if (!_shown || !ReferenceEquals(__instance, _window)) return;
                if (MultiCurrencyPlugin.Enabled.Value && MultiCurrencyPlugin.CompactQuoteArea.Value) TryCompactQuoteArea(__instance);
                else TryRestoreQuoteArea(__instance);
                if (!MultiCurrencyPlugin.Enabled.Value || !MultiCurrencyPlugin.GroupedQuotes.Value)
                {
                    if (_panelRoot != null) DestroyPanel();
                    if (_groups.Count > 0) _groups.Clear();
                    _active = null;
                    _lastSignature = string.Empty;
                    return;
                }

                RagfairNewOfferContext context = GetField<RagfairNewOfferContext>(__instance, "_offerContext");
                if (context == null) return;

                List<Item> selected = new List<Item>();
                foreach (Item item in context.SelectedItems)
                {
                    if (item != null) selected.Add(item);
                }
                selected.Sort(delegate(Item a, Item b) { return string.CompareOrdinal(a.TemplateId.ToString() + "|" + a.Id, b.TemplateId.ToString() + "|" + b.Id); });

                string signature = BuildSignature(selected);
                if (signature == _lastSignature)
                {
                    if (_groups.Count >= 2)
                    {
                        Item selectedNow = GetField<Item>(__instance, "_selectedItem");
                        if (_active != null && selectedNow != null && !ReferenceEquals(selectedNow, _active.Representative) && !SameKind(selectedNow, _active.Representative))
                        {
                            Log("active mismatch (native selected item changed), restoring green area to active card");
                            ActivateGroup(__instance, _active, true);
                        }
                        else { SyncActiveState(__instance); UpdateStatus(__instance); }
                    }
                    return;
                }
                _lastSignature = signature;
                _notice = string.Empty;

                if (selected.Count == 0)
                {
                    _groups.Clear();
                    _active = null;
                    DestroyPanel();
                    return;
                }

                if (!_skipNextSync) SyncActiveState(__instance);
                _skipNextSync = false;
                BuildGroups(selected);
                if (_active == null || !_groups.Contains(_active)) _active = _groups[0];

                if (_groups.Count >= 2)
                {
                    RebuildPanel(__instance);
                    ActivateGroup(__instance, _active, true);
                    UpdateStatus(__instance);
                }
                else
                {
                    DestroyPanel();
                    ActivateGroup(__instance, _groups[0], true);
                }
            }
            catch (Exception ex) { LogError("grouped update failed: " + ex); }
        }

        private static bool AddOfferPrefix(AddOfferWindow __instance)
        {
            if (!_shown || !ReferenceEquals(__instance, _window)) return true;
            if (!MultiCurrencyPlugin.Enabled.Value || !MultiCurrencyPlugin.GroupedQuotes.Value) return true;
            if (_groups.Count < 2) return true;
            try { SubmitGrouped(__instance); }
            catch (Exception ex) { LogError("grouped submit failed: " + ex); }
            return false;
        }

        // ---------------------------------------------------------------- selection -> groups

        private static string BuildSignature(List<Item> items)
        {
            if (items.Count == 0) return string.Empty;
            List<string> ids = new List<string>();
            for (int i = 0; i < items.Count; i++) ids.Add(items[i].Id);
            ids.Sort(StringComparer.Ordinal);
            return string.Join("|", ids.ToArray());
        }

        private static bool SameKind(Item a, Item b)
        {
            if (a == null || b == null) return false;
            try { return a.Compare(b); }
            catch (Exception) { return false; }
        }

        private static int StackQuantity(Item item)
        {
            if (item == null) return 0;
            try
            {
                int count = item.StackObjectsCount;
                return count > 0 ? count : 1;
            }
            catch (Exception) { return 1; }
        }

        private static void BuildGroups(List<Item> items)
        {
            GroupEntry[] assignment = new GroupEntry[items.Count];
            List<GroupEntry> next = new List<GroupEntry>();

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                GroupEntry found = null;
                for (int j = 0; j < next.Count; j++)
                {
                    if (SameKind(next[j].Representative, item)) { found = next[j]; break; }
                }
                if (found == null)
                {
                    for (int j = 0; j < _groups.Count; j++)
                    {
                        GroupEntry old = _groups[j];
                        if (next.Contains(old)) continue;
                        if (SameKind(old.Representative, item)) { found = old; break; }
                    }
                }
                if (found == null) found = new GroupEntry { Representative = item };
                if (found.Representative == null) found.Representative = item;
                assignment[i] = found;
                // next[] is the group list. A matching item used to re-add the SAME GroupEntry
                // for every item in the kind, producing N duplicate cards (each counting all N
                // items and the same N-item payload). Only the first reference belongs here.
                if (!next.Contains(found)) next.Add(found);
            }

            for (int i = 0; i < next.Count; i++)
            {
                GroupEntry g = next[i];
                g.Items.Clear();
                g.Quantity = 0;
                g.Card = null;
                g.CardBackground = null;
                g.CardOutline = null;
                g.PriceTag = null;
            }
            for (int i = 0; i < items.Count; i++)
            {
                GroupEntry g = assignment[i];
                g.Items.Add(items[i]);
                g.Quantity += StackQuantity(items[i]);
            }

            _groups.Clear();
            _groups.AddRange(next);
        }

        // ---------------------------------------------------------------- native currency views

        private static List<RequirementView> CollectRequirementViews(AddOfferWindow window)
        {
            List<RequirementView> views = new List<RequirementView>();
            RequirementView rub = GetField<RequirementView>(window, "_rubRequirementView");
            if (rub != null) views.Add(rub);
            RequirementView[] array = GetField<RequirementView[]>(window, "_requirementViews");
            if (array != null)
                for (int i = 0; i < array.Length; i++)
                    if (array[i] != null && !views.Contains(array[i])) views.Add(array[i]);
            return views;
        }

        private static List<RequirementView> CollectCurrencyViews(AddOfferWindow window)
        {
            List<RequirementView> all = CollectRequirementViews(window);
            List<RequirementView> result = new List<RequirementView>();
            for (int i = 0; i < all.Count; i++)
            {
                ECurrencyType c = all[i]._currency;
                if (c == ECurrencyType.RUB || c == ECurrencyType.USD || c == ECurrencyType.EUR) result.Add(all[i]);
            }
            return result;
        }

        private static int ReadRequirementCount(RequirementView view)
        {
            if (view == null) return 0;
            try { return view.Requirement.IntCount; }
            catch (Exception) { return 0; }
        }

        private static string CurrencyTemplateId(AddOfferWindow window, ECurrencyType currency)
        {
            List<RequirementView> views = CollectRequirementViews(window);
            for (int i = 0; i < views.Count; i++)
            {
                if (views[i] != null && views[i]._currency == currency)
                {
                    try { return views[i].Requirement.TemplateId; }
                    catch (Exception) { }
                }
            }
            return null;
        }

        /// <summary>Store the three native currency inputs (the green quote editor) into the active group.</summary>
        private static void SyncActiveState(AddOfferWindow window)
        {
            if (_loadingGroup || _active == null) return;
            try
            {
                List<RequirementView> views = CollectCurrencyViews(window);
                int nonzero = 0;
                ECurrencyType picked = _active.Currency;
                int price = 0;
                for (int i = 0; i < views.Count; i++)
                {
                    int n = ReadRequirementCount(views[i]);
                    if (n > 0)
                    {
                        nonzero++;
                        if (nonzero == 1) { picked = views[i]._currency; price = n; }
                    }
                }
                if (nonzero >= 1) { _active.Currency = picked; _active.Price = price; }
                else _active.Price = 0;
            }
            catch (Exception ex) { LogError("sync active state failed: " + ex); }
        }

        /// <summary>Load the active group's currency/price back into the native RequirementViews.</summary>
        private static void LoadEntryIntoViews(AddOfferWindow window, GroupEntry entry)
        {
            List<RequirementView> views = CollectCurrencyViews(window);
            for (int i = 0; i < views.Count; i++)
            {
                RequirementView view = views[i];
                try
                {
                    bool selectedCurrency = view._currency == entry.Currency;
                    view.SetValue(selectedCurrency && entry.Price > 0 ? entry.Price.ToString(CultureInfo.InvariantCulture) : string.Empty);
                }
                catch (Exception ex) { LogError("load requirement view failed: " + ex); }
            }
        }

        private static void ActivateGroup(AddOfferWindow window, GroupEntry entry, bool force)
        {
            if (entry == null) return;
            if (!ReferenceEquals(_active, entry))
            {
                if (_active != null) SyncActiveState(window);
                _active = entry;
                force = true;
            }
            if (!force) { RefreshCardStyles(); UpdateStatus(window); return; }

            _loadingGroup = true;
            try
            {
                // EFT ItemSelectionChanged() uses _offerContext.SelectedItem (not its item arg) for the
                // preview/labels and writes that back to _selectedItem. Make it our active kind, and
                // null _selectedItem so its "template changed" block really refreshes the green area.
                RagfairNewOfferContext context = GetField<RagfairNewOfferContext>(window, "_offerContext");
                if (context != null) context.SelectedItem = entry.Representative;
                FieldInfo selectedItemField = typeof(AddOfferWindow).GetField("_selectedItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (selectedItemField != null) selectedItemField.SetValue(window, null);
                window.ItemSelectionChanged(entry.Representative, true); // native: preview + ItemInfoWindowLabels + price panel
                LoadEntryIntoViews(window, entry);
                window.SetPrices();
            }
            catch (Exception ex) { LogError("activate group failed: " + ex); }
            finally { _loadingGroup = false; }

            UpdateSelectedCountLabel(window);
            RefreshCardStyles();
            UpdateStatus(window);
        }

        private static void UpdateSelectedCountLabel(AddOfferWindow window)
        {
            if (window == null || _active == null) return;
            TextMeshProUGUI label = GetField<TextMeshProUGUI>(window, "_selectedCountLabel");
            if (label != null)
            {
                string want = "\u00D7" + _active.Quantity.ToString(CultureInfo.InvariantCulture);
                if (label.text != want) label.text = want;
            }
        }

        private static void OnCardClicked(GroupEntry entry)
        {
            try
            {
                if (!_shown || entry == null) return;
                if (ReferenceEquals(entry, _active)) return;
                ActivateGroup(_window, entry, true);
            }
            catch (Exception ex) { LogError("card click failed: " + ex); }
        }

        // ---------------------------------------------------------------- readonly pending cards (under fee row)

        private static void SetTopStretch(RectTransform rt, float top, float height, float leftPad, float rightPad)
        {
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2((leftPad - rightPad) * 0.5f, -top);
            rt.sizeDelta = new Vector2(-(leftPad + rightPad), height);
        }

        private static TextMeshProUGUI CloneText(TextMeshProUGUI template, Transform parent, string name)
        {
            TextMeshProUGUI text = UnityEngine.Object.Instantiate<TextMeshProUGUI>(template, parent, false);
            text.name = name;
            text.raycastTarget = false;
            return text;
        }

        private static Transform FindRequirementPart(AddOfferWindow window)
        {
            Transform inner = window.transform.Find("Inner");
            if (inner == null) return null;
            return inner.Find("Contents/Right Part/RequirementContainer/RequirementPart");
        }

        // ---------------------------------------------------------------- compact vertical gaps (v0.8.1)

        private static int _compactedWindowId;

        private sealed class CompactGroupSnapshot
        {
            public HorizontalOrVerticalLayoutGroup Group;
            public float Spacing;
            public int PadTop;
            public int PadBottom;
        }

        private static readonly List<CompactGroupSnapshot> _compactSnapshots = new List<CompactGroupSnapshot>();

        /// <summary>
        /// Shrink only the empty vertical space between the quote-area blocks. The blocks keep
        /// their own height and scale: this changes LayoutGroup spacing/padding, never a RectTransform
        /// scale or a control's preferred size. Applied once per window instance.
        /// </summary>
        private static void TryCompactQuoteArea(AddOfferWindow window)
        {
            if (window == null || !MultiCurrencyPlugin.CompactQuoteArea.Value) return;
            int id = window.GetInstanceID();
            if (_compactedWindowId == id) return;
            _compactedWindowId = id;
            try
            {
                Transform reqPart = FindRequirementPart(window);
                if (reqPart == null) { LogError("compact: RequirementPart not found"); return; }

                _compactSnapshots.Clear();
                VerticalLayoutGroup root = reqPart.GetComponent<VerticalLayoutGroup>();
                RememberCompactValues(root);
                HorizontalOrVerticalLayoutGroup[] groups = reqPart.GetComponentsInChildren<HorizontalOrVerticalLayoutGroup>(true);
                for (int i = 0; i < groups.Length; i++) RememberCompactValues(groups[i]);

                if (root != null)
                {
                    float oldSpacing = root.spacing;
                    float wanted = Mathf.Min(oldSpacing, MultiCurrencyPlugin.CompactQuoteGap.Value);
                    root.spacing = wanted;
                    RectOffset p = root.padding;
                    int oldTop = p.top, oldBottom = p.bottom;
                    p.top = Mathf.Min(oldTop, 2);
                    p.bottom = Mathf.Min(oldBottom, 2);
                    Log("compact root: spacing " + oldSpacing.ToString("0.##") + " -> " + wanted.ToString("0.##")
                        + "; padding top/bottom " + oldTop + "/" + oldBottom + " -> " + p.top + "/" + p.bottom);
                }

                for (int i = 0; i < groups.Length; i++)
                {
                    HorizontalOrVerticalLayoutGroup g = groups[i];
                    if (g == null || ReferenceEquals(g, root)) continue;
                    VerticalLayoutGroup vlg = g as VerticalLayoutGroup;
                    if (vlg != null && vlg.spacing > 2f)
                    {
                        float old = vlg.spacing;
                        vlg.spacing = 2f;
                        Log("compact child VLG '" + vlg.name + "': spacing " + old.ToString("0.##") + " -> 2");
                    }
                    RectOffset p2 = g.padding;
                    if (p2.top > 2 || p2.bottom > 2)
                    {
                        int oTop = p2.top, oBottom = p2.bottom;
                        p2.top = Mathf.Min(oTop, 2);
                        p2.bottom = Mathf.Min(oBottom, 2);
                        Log("compact child H/VLG '" + g.name + "': padding top/bottom " + oTop + "/" + oBottom + " -> " + p2.top + "/" + p2.bottom);
                    }
                }

                if (MultiCurrencyPlugin.DumpLayout.Value) LogQuoteAreaMetrics(reqPart, 0);
                LayoutRebuilder.ForceRebuildLayoutImmediate(reqPart as RectTransform);
            }
            catch (Exception ex) { LogError("compact quote area failed: " + ex); }
        }

        private static void RememberCompactValues(HorizontalOrVerticalLayoutGroup g)
        {
            if (g == null) return;
            for (int i = 0; i < _compactSnapshots.Count; i++)
                if (ReferenceEquals(_compactSnapshots[i].Group, g)) return;
            _compactSnapshots.Add(new CompactGroupSnapshot
            {
                Group = g,
                Spacing = g.spacing,
                PadTop = g.padding.top,
                PadBottom = g.padding.bottom
            });
        }

        /// <summary>Restore the exact spacing/padding captured before the first compaction.</summary>
        private static bool TryRestoreQuoteArea(AddOfferWindow window)
        {
            if (window == null || _compactedWindowId != window.GetInstanceID() || _compactSnapshots.Count == 0) return false;
            try
            {
                for (int i = 0; i < _compactSnapshots.Count; i++)
                {
                    CompactGroupSnapshot s = _compactSnapshots[i];
                    if (s.Group == null) continue;
                    s.Group.spacing = s.Spacing;
                    s.Group.padding.top = s.PadTop;
                    s.Group.padding.bottom = s.PadBottom;
                }
                _compactSnapshots.Clear();
                _compactedWindowId = 0;
                Transform reqPart = FindRequirementPart(window);
                if (reqPart != null) LayoutRebuilder.ForceRebuildLayoutImmediate(reqPart as RectTransform);
                Log("compact restored: CompactQuoteArea is off");
                return true;
            }
            catch (Exception ex) { LogError("restore quote area failed: " + ex); return false; }
        }

        private static void LogQuoteAreaMetrics(Transform t, int depth)
        {
            if (t == null || depth > 4) return;
            string s = string.Empty;
            RectTransform r = t as RectTransform;
            if (r != null) s += " rectH=" + r.rect.height.ToString("0.##");
            VerticalLayoutGroup v = t.GetComponent<VerticalLayoutGroup>();
            if (v != null)
                s += " VLG[spacing=" + v.spacing.ToString("0.##") + " padT/B=" + v.padding.top + "/" + v.padding.bottom +
                     " childControlH=" + v.childControlHeight + " childForceH=" + v.childForceExpandHeight + "]";
            HorizontalLayoutGroup h = t.GetComponent<HorizontalLayoutGroup>();
            if (h != null)
                s += " HLG[spacing=" + h.spacing.ToString("0.##") + " padT/B=" + h.padding.top + "/" + h.padding.bottom + "]";
            LayoutElement le = t.GetComponent<LayoutElement>();
            if (le != null)
                s += " LE[minH=" + le.minHeight.ToString("0.##") + " prefH=" + le.preferredHeight.ToString("0.##") +
                     " flexH=" + le.flexibleHeight.ToString("0.##") + " ignore=" + le.ignoreLayout + "]";
            if (s.Length > 0)
                Log("metric " + new string(' ', depth * 2) + t.name + ":" + s);
            for (int i = 0; i < t.childCount; i++) LogQuoteAreaMetrics(t.GetChild(i), depth + 1);
        }


        private static void RebuildPanel(AddOfferWindow window)
        {
            DestroyPanel();

            Transform reqPart = FindRequirementPart(window);
            if (reqPart == null) { LogError("pending panel: RequirementPart not found"); return; }
            Transform placePanel = reqPart.Find("PlaceOfferPanel");
            if (placePanel == null) { LogError("pending panel: PlaceOfferPanel not found"); return; }

            TextMeshProUGUI titleTemplate = GetField<TextMeshProUGUI>(window, "_categoryLabel");
            if (titleTemplate == null) { LogError("pending panel: no text template"); return; }

            GameObject rootGo = new GameObject(PanelName, typeof(RectTransform));
            RectTransform root = rootGo.GetComponent<RectTransform>();
            root.SetParent(reqPart, false);
            root.SetSiblingIndex(placePanel.GetSiblingIndex());
            LayoutElement layout = rootGo.AddComponent<LayoutElement>();
            layout.preferredHeight = PanelHeight;
            layout.minHeight = PanelHeight;
            layout.flexibleHeight = 0f;
            Image background = rootGo.AddComponent<Image>();
            background.color = new Color(0.045f, 0.048f, 0.055f, 0.96f);
            background.raycastTarget = true;
            _panelRoot = root;

            _quotaLabel = CloneText(titleTemplate, root, "RMC_PendingQuota");
            SetTopStretch(_quotaLabel.rectTransform, 0f, HeaderHeight, 6f, 6f);
            _quotaLabel.fontSize = 11.5f;
            _quotaLabel.enableWordWrapping = false;
            _quotaLabel.alignment = TextAlignmentOptions.Left;
            _quotaLabel.color = new Color(0.78f, 0.81f, 0.86f, 1f);
            _quotaLabel.text = "\u5F85\u4E0A\u67B6\uFF1A\u8BFB\u53D6\u4E2D\u2026";

            GameObject viewportGo = new GameObject("RMC_PendingViewport", typeof(RectTransform));
            RectTransform viewport = viewportGo.GetComponent<RectTransform>();
            viewport.SetParent(root, false);
            SetTopStretch(viewport, HeaderHeight, PanelHeight - HeaderHeight - ViewportPadding, 4f, 4f);
            Image viewportHit = viewportGo.AddComponent<Image>();
            viewportHit.color = new Color(0f, 0f, 0f, 0f);
            viewportHit.raycastTarget = true;
            viewportGo.AddComponent<RectMask2D>();
            _panelViewport = viewport;

            GameObject contentGo = new GameObject("RMC_PendingCards", typeof(RectTransform));
            RectTransform content = contentGo.GetComponent<RectTransform>();
            content.SetParent(viewport, false);
            content.anchorMin = new Vector2(0f, 1f);
            content.anchorMax = new Vector2(1f, 1f);
            content.pivot = new Vector2(0.5f, 1f);
            content.anchoredPosition = Vector2.zero;

            int rows = Math.Max(1, (_groups.Count + Columns - 1) / Columns);
            content.sizeDelta = new Vector2(0f, rows * RowHeight);
            Image contentHit = contentGo.AddComponent<Image>();
            contentHit.color = new Color(0f, 0f, 0f, 0f);
            contentHit.raycastTarget = true;

            _scroll = viewportGo.AddComponent<ScrollRect>();
            _scroll.viewport = viewport;
            _scroll.content = content;
            _scroll.horizontal = false;
            _scroll.vertical = true;
            _scroll.movementType = ScrollRect.MovementType.Clamped;
            _scroll.scrollSensitivity = 28f;
            _scroll.inertia = false;

            RectTransform reqRect = reqPart as RectTransform;
            float width = reqRect != null ? reqRect.rect.width : 502f;
            if (width < 100f) width = 502f;
            // The vertical LayoutGroup controls height; width must be declared here (or it collapses to 0).
            layout.preferredWidth = width;
            layout.minWidth = width;
            layout.flexibleWidth = 0f;
            root.anchorMin = new Vector2(0f, 1f);
            root.anchorMax = new Vector2(1f, 1f);
            root.pivot = new Vector2(0.5f, 1f);
            float usable = width - 8f;
            float cardWidth = (usable - CardGap * (Columns - 1)) / Columns;

            for (int i = 0; i < _groups.Count; i++)
            {
                GroupEntry entry = _groups[i];
                GameObject cardGo = new GameObject("RMC_PendingCard_" + i, typeof(RectTransform));
                RectTransform card = cardGo.GetComponent<RectTransform>();
                card.SetParent(content, false);
                int col = i % Columns;
                int row = i / Columns;
                card.anchorMin = card.anchorMax = new Vector2(0f, 1f);
                card.pivot = new Vector2(0f, 1f);
                card.anchoredPosition = new Vector2(col * (cardWidth + CardGap), -row * RowHeight);
                card.sizeDelta = new Vector2(cardWidth, CardHeight);

                Image cardBg = cardGo.AddComponent<Image>();
                cardBg.color = new Color(0.105f, 0.115f, 0.130f, 0.98f);
                cardBg.raycastTarget = true;

                Button button = cardGo.AddComponent<Button>();
                button.targetGraphic = cardBg;
                button.transition = Selectable.Transition.None;
                GroupEntry capturedEntry = entry;
                button.onClick.AddListener(new UnityEngine.Events.UnityAction(delegate { OnCardClicked(capturedEntry); }));

                Outline outline = cardGo.AddComponent<Outline>();
                outline.effectColor = new Color(1f, 0.78f, 0.25f, 0.95f);
                outline.effectDistance = new Vector2(2f, -2f);
                outline.useGraphicAlpha = true;
                outline.enabled = false;

                // Item thumbnail: reuse the vanilla ItemView's already loaded sprite.
                GameObject iconGo = new GameObject("RMC_PendingIcon", typeof(RectTransform));
                RectTransform iconRect = iconGo.GetComponent<RectTransform>();
                iconRect.SetParent(card, false);
                iconRect.anchorMin = iconRect.anchorMax = new Vector2(0f, 1f);
                iconRect.pivot = new Vector2(0f, 1f);
                iconRect.anchoredPosition = new Vector2(5f, -7f);
                iconRect.sizeDelta = new Vector2(42f, 42f);
                Image icon = iconGo.AddComponent<Image>();
                icon.raycastTarget = false;
                icon.preserveAspect = true;
                icon.color = Color.white;
                Sprite sprite = FindPendingIcon(window, entry);
                if (sprite != null)
                {
                    icon.sprite = sprite;
                    icon.enabled = true;
                }
                else icon.enabled = false;

                TextMeshProUGUI name = CloneText(titleTemplate, card, "RMC_PendingName_" + i);
                name.text = ShortenName(entry.Representative.ShortName.Localized(null));
                name.fontSize = 12f;
                name.enableWordWrapping = false;
                name.alignment = TextAlignmentOptions.MidlineLeft;
                name.color = new Color(0.90f, 0.90f, 0.85f, 1f);
                name.rectTransform.anchorMin = name.rectTransform.anchorMax = new Vector2(0f, 1f);
                name.rectTransform.pivot = new Vector2(0f, 1f);
                name.rectTransform.anchoredPosition = new Vector2(50f, -6f);
                name.rectTransform.sizeDelta = new Vector2(cardWidth - 54f, 22f);

                TextMeshProUGUI qty = CloneText(titleTemplate, card, "RMC_PendingQty_" + i);
                qty.text = "\u00D7" + entry.Quantity.ToString(CultureInfo.InvariantCulture);
                qty.fontSize = 12.5f;
                qty.enableWordWrapping = false;
                qty.alignment = TextAlignmentOptions.MidlineLeft;
                qty.color = new Color(0.96f, 0.78f, 0.30f, 1f);
                qty.rectTransform.anchorMin = qty.rectTransform.anchorMax = new Vector2(0f, 1f);
                qty.rectTransform.pivot = new Vector2(0f, 1f);
                qty.rectTransform.anchoredPosition = new Vector2(50f, -27f);
                qty.rectTransform.sizeDelta = new Vector2(cardWidth - 54f, 20f);

                // Read-only price state tag, right aligned on the qty row. Not a Button:
                // CloneText sets raycastTarget=false, the card Button behind it still works.
                TextMeshProUGUI priceTag = CloneText(titleTemplate, card, "RMC_PendingPriceTag_" + i);
                priceTag.fontSize = 11f;
                priceTag.enableWordWrapping = false;
                priceTag.alignment = TextAlignmentOptions.MidlineRight;
                priceTag.rectTransform.anchorMin = priceTag.rectTransform.anchorMax = new Vector2(1f, 1f);
                priceTag.rectTransform.pivot = new Vector2(1f, 1f);
                priceTag.rectTransform.anchoredPosition = new Vector2(-4f, -27f);
                priceTag.rectTransform.sizeDelta = new Vector2(96f, 20f);
                entry.PriceTag = priceTag;

                entry.Card = cardGo;
                entry.CardBackground = cardBg;
                entry.CardOutline = outline;
            }

            _scroll.verticalNormalizedPosition = 1f;
            RefreshCardStyles();
            RefreshPriceTags();
            RectTransform placeRect = placePanel as RectTransform;
            if (placeRect != null) FitPanelToButton(reqPart as RectTransform, root, placeRect);
            Log("pending panel rebuilt: groups=" + _groups.Count + " width=" + width.ToString("0.#") + " panelH=" + root.rect.height.ToString("0.##"));
        }

        // ---------------------------------------------------------------- panel grows to the submit button (v0.8.2)

        /// <summary>
        /// The pending panel used to be a fixed 104 units tall and left a big dead gap above
        /// the submit button. Measure the real layout instead of hard-coding a resolution:
        /// current top stays put, the bottom grows down to the top of PlaceOfferPanel minus the
        /// parent's own spacing (the same gap the VLG puts between every other block).
        /// PlaceOfferPanel has ignoreLayout=true, so the VLG never reserves its space for us.
        /// </summary>
        private static void MeasureLocalY(RectTransform reference, RectTransform target, out float minY, out float maxY)
        {
            Vector3[] corners = new Vector3[4];
            target.GetWorldCorners(corners);
            minY = float.MaxValue;
            maxY = float.MinValue;
            for (int i = 0; i < 4; i++)
            {
                float y = reference.InverseTransformPoint(corners[i]).y;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }

        private static float ComputeWantedPanelHeight(RectTransform reqRect, RectTransform root, RectTransform placeRect, out float gap, out float rootBottom, out float buttonTop)
        {
            VerticalLayoutGroup parent = reqRect.GetComponent<VerticalLayoutGroup>();
            gap = parent != null ? parent.spacing : 8f;
            // GetWorldCorners on the panel root only: RectTransformUtility's bounds helper would
            // union all scroll-content children and report a bogus bottom for long lists.
            float rootTop, placeBottom;
            MeasureLocalY(reqRect, root, out rootBottom, out rootTop);
            MeasureLocalY(reqRect, placeRect, out placeBottom, out buttonTop);
            // rootBottom is the panel's bottom edge; buttonTop is the submit button's top edge.
            // The free space below the panel is (rootBottom - buttonTop), not its negative.
            float wanted = (rootTop - buttonTop) - gap;
            float minimum = HeaderHeight + RowHeight + ViewportPadding;
            return wanted < minimum ? minimum : wanted;
        }

        private static void ApplyPanelHeight(float height)
        {
            if (_panelRoot == null) return;
            LayoutElement layout = _panelRoot.GetComponent<LayoutElement>();
            if (layout != null)
            {
                layout.preferredHeight = height;
                layout.minHeight = height;
                layout.flexibleHeight = 0f;
            }
            if (_panelViewport != null)
            {
                SetTopStretch(_panelViewport, HeaderHeight, Mathf.Max(1f, height - HeaderHeight - ViewportPadding), 4f, 4f);
            }
        }

        private static void FitPanelToButton(RectTransform reqRect, RectTransform root, RectTransform placeRect)
        {
            if (reqRect == null || root == null || placeRect == null) return;
            try
            {
                LayoutRebuilder.ForceRebuildLayoutImmediate(reqRect);
                float gap, rootBottom, buttonTop;
                float current = root.rect.height;
                float wanted = ComputeWantedPanelHeight(reqRect, root, placeRect, out gap, out rootBottom, out buttonTop);
                ApplyPanelHeight(wanted);
                LayoutRebuilder.ForceRebuildLayoutImmediate(reqRect);
                Log("pending panel fitted: height " + current.ToString("0.##") + " -> " + wanted.ToString("0.##")
                    + "; buttonTop-rootBottom=" + (buttonTop - rootBottom).ToString("0.##")
                    + " gap=" + gap.ToString("0.##") + "; rows=" + Mathf.Max(1, (int)((wanted - HeaderHeight - ViewportPadding) / RowHeight)).ToString());
            }
            catch (Exception ex) { LogError("fit pending panel failed: " + ex); }
        }

        /// <summary>Cheap per-frame check; only re-layout when the fitting changed (e.g. F12 toggled CompactQuoteArea).</summary>
        private static void RefreshPanelHeight()
        {
            if (_panelRoot == null) return;
            try
            {
                RectTransform reqRect = _panelRoot.parent as RectTransform;
                Transform place = reqRect != null ? reqRect.Find("PlaceOfferPanel") : null;
                RectTransform placeRect = place as RectTransform;
                if (reqRect == null || placeRect == null) return;
                float gap, rootBottom, buttonTop;
                float current = _panelRoot.rect.height;
                float wanted = ComputeWantedPanelHeight(reqRect, _panelRoot, placeRect, out gap, out rootBottom, out buttonTop);
                if (Mathf.Abs(wanted - current) < 0.75f) return;
                ApplyPanelHeight(wanted);
                LayoutRebuilder.ForceRebuildLayoutImmediate(reqRect);
                Log("pending panel refitted: height " + current.ToString("0.##") + " -> " + wanted.ToString("0.##") + " (spacing " + gap.ToString("0.##") + ")");
            }
            catch (Exception ex) { LogError("refresh pending panel fit failed: " + ex); }
        }

        private static string ShortenName(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= 16) return text;
            return text.Substring(0, 15) + "\u2026";
        }

        private static Sprite FindPendingIcon(AddOfferWindow window, GroupEntry entry)
        {
            try
            {
                RagfairNewOfferItemView[] views = window.GetComponentsInChildren<RagfairNewOfferItemView>(true);
                for (int i = 0; i < views.Length; i++)
                {
                    RagfairNewOfferItemView view = views[i];
                    if (view == null || view.Item == null) continue;
                    if (!ReferenceEquals(view.Item, entry.Representative) && view.Item.Id != entry.Representative.Id)
                    {
                        bool matchedItem = false;
                        for (int k = 0; k < entry.Items.Count; k++) if (view.Item.Id == entry.Items[k].Id) { matchedItem = true; break; }
                        if (!matchedItem) continue;
                    }
                    Image main = view.MainImage;
                    if (main != null && main.sprite != null) return main.sprite;
                }
            }
            catch (Exception ex) { LogError("find pending icon failed: " + ex); }
            return null;
        }

        private static string PriceTagText(GroupEntry g)
        {
            if (g == null) return string.Empty;
            if (g.Price <= 0) return "\u672A\u6807\u4EF7";
            string number = g.Price.ToString("N0", CultureInfo.InvariantCulture);
            if (g.Currency == ECurrencyType.USD) return "\u5DF2\u6807\u4EF7 $" + number;
            if (g.Currency == ECurrencyType.EUR) return "\u5DF2\u6807\u4EF7 \u20AC" + number;
            return "\u5DF2\u6807\u4EF7 " + number + " \u20BD";
        }

        private static void RefreshPriceTags()
        {
            for (int i = 0; i < _groups.Count; i++)
            {
                GroupEntry g = _groups[i];
                if (g.PriceTag == null) continue;
                string text = PriceTagText(g);
                if (g.PriceTag.text != text) g.PriceTag.text = text;
                Color color = g.Price <= 0
                    ? new Color(1f, 0.68f, 0.33f, 1f)
                    : new Color(0.60f, 0.89f, 0.65f, 1f);
                if (g.PriceTag.color != color) g.PriceTag.color = color;
            }
        }

        private static void RefreshCardStyles()
        {
            for (int i = 0; i < _groups.Count; i++)
            {
                GroupEntry g = _groups[i];
                if (g.CardBackground == null) continue;
                bool selected = ReferenceEquals(g, _active);
                g.CardBackground.color = selected
                    ? new Color(0.30f, 0.24f, 0.11f, 0.98f)
                    : new Color(0.105f, 0.115f, 0.130f, 0.98f);
                if (g.CardOutline != null) g.CardOutline.enabled = selected;
            }
        }

        private static void DestroyPanel()
        {
            if (_panelRoot != null)
            {
                GameObject old = _panelRoot.gameObject;
                old.SetActive(false);
                UnityEngine.Object.Destroy(old);
                _panelRoot = null;
            }
            _scroll = null;
            _quotaLabel = null;
            _panelViewport = null;
            for (int i = 0; i < _groups.Count; i++)
            {
                _groups[i].Card = null;
                _groups[i].CardBackground = null;
                _groups[i].CardOutline = null;
                _groups[i].PriceTag = null;
            }
        }

        // ---------------------------------------------------------------- quota + status

        private static int GetRemaining(AddOfferWindow window, out int myCount, out int maxCount)
        {
            myCount = 0;
            maxCount = 0;
            RagFair ragfair = GetField<RagFair>(window, "_ragfair");
            if (ragfair == null) return 0;
            try
            {
                myCount = ragfair.MyOffersCount;
                maxCount = ragfair.MaxOffersCount;
            }
            catch (Exception) { return 0; }
            return Math.Max(0, maxCount - myCount);
        }

        private static void UpdateStatus(AddOfferWindow window)
        {
            if (window == null || _groups.Count < 2) return;
            SyncActiveState(window);
            RefreshPriceTags();
            UpdateSelectedCountLabel(window);
            RefreshPanelHeight();

            int myCount, maxCount;
            int remaining = GetRemaining(window, out myCount, out maxCount);
            bool haveRagfair = GetField<RagFair>(window, "_ragfair") != null;
            int missing = 0, total = 0;
            for (int i = 0; i < _groups.Count; i++)
            {
                if (_groups[i].Price <= 0) missing++;
                total += _groups[i].Quantity;
            }
            bool quotaOk = haveRagfair && _groups.Count <= remaining;
            bool ready = quotaOk && missing == 0;

            DefaultUIButton button = GetField<DefaultUIButton>(window, "_addOfferButton");
            if (button != null && button.Interactable != ready) button.Interactable = ready;
            if (_quotaLabel == null) return;

            bool noticeActive = !string.IsNullOrEmpty(_notice) && Time.unscaledTime < _noticeUntil;
            string text;
            Color color;
            if (noticeActive) { text = _notice; color = new Color(1f, 0.70f, 0.35f, 1f); }
            else if (!haveRagfair) { text = "\u5F85\u4E0A\u67B6 " + _groups.Count + " \u7C7B \u00B7 \u5728\u552E\u989D\u5EA6\u8BFB\u53D6\u5931\u8D25\uFF0C\u6682\u4E0D\u53EF\u63D0\u4EA4"; color = new Color(1f, 0.55f, 0.35f, 1f); }
            else if (!quotaOk)
            {
                int over = _groups.Count - remaining;
                text = "\u5728\u552E " + myCount + "/" + maxCount + " \u00B7 \u8FD8\u80FD\u4E0A " + remaining + " \u7C7B \u00B7 \u5DF2\u9009 " + _groups.Count + " \u7C7B\uFF0C\u8D85\u51FA " + over + " \u7C7B\uFF1A\u8BF7\u53D6\u6D88 " + over + " \u7C7B\u6216\u7B49\u7A7A\u4F4D";
                color = new Color(1f, 0.60f, 0.35f, 1f);
            }
            else if (missing > 0)
            {
                text = "\u5728\u552E " + myCount + "/" + maxCount + " \u00B7 \u8FD8\u80FD\u4E0A " + remaining + " \u7C7B \u00B7 \u5F85\u4E0A\u67B6 " + _groups.Count + " \u7C7B/" + total + " \u4EF6 \u00B7 \u8FD8\u5DEE " + missing + " \u7C7B\u672A\u586B\u5355\u4EF7";
                color = new Color(0.78f, 0.81f, 0.86f, 1f);
            }
            else
            {
                text = "\u5728\u552E " + myCount + "/" + maxCount + " \u00B7 \u8FD8\u80FD\u4E0A " + remaining + " \u7C7B \u00B7 \u5DF2\u5C31\u7EEA\uFF1A\u63D0\u4EA4\u5C06\u62C6\u6210 " + _groups.Count + " \u5F20\u72EC\u7ACB\u62A5\u4EF7\u5355";
                color = new Color(0.68f, 0.87f, 0.62f, 1f);
            }
            if (_quotaLabel.text != text) _quotaLabel.text = text;
            if (_quotaLabel.color != color) _quotaLabel.color = color;
        }

        private static void Notice(string text)
        {
            _notice = text;
            _noticeUntil = Time.unscaledTime + 4f;
            Log("notice: " + text);
            if (_window != null) UpdateStatus(_window);
        }

        // ---------------------------------------------------------------- submitting

        private static void SubmitGrouped(AddOfferWindow window)
        {
            if (_groups.Count < 2) return;
            SyncActiveState(window);
            _notice = string.Empty;

            // Safety net: a selected item that was sold/moved has no parent. Never let
            // item.Parent explode inside SubmitGrouped: drop it from the selection and ask
            // the player to review the (rebuilding) pending list instead.
            RagfairNewOfferContext selectedContext = GetField<RagfairNewOfferContext>(window, "_offerContext");
            if (selectedContext != null)
            {
                List<Item> currentSelection = new List<Item>();
                foreach (Item item in selectedContext.SelectedItems)
                {
                    if (item != null) currentSelection.Add(item);
                }
                int staleCount = 0;
                for (int i = 0; i < currentSelection.Count; i++)
                {
                    bool attached;
                    try { attached = currentSelection[i].CurrentAddress != null; }
                    catch (Exception) { attached = false; }
                    if (attached) continue;
                    try
                    {
                        selectedContext.DeselectItem(currentSelection[i]);
                        staleCount++;
                        Log("stale selected item dropped before submit: " + currentSelection[i].Id + " (" + currentSelection[i].ShortName + ")");
                    }
                    catch (Exception ex) { LogError("drop stale selection failed: " + ex); }
                }
                if (staleCount > 0)
                {
                    _lastSignature = string.Empty;
                    _notice = "\u6709 " + staleCount + " \u4EF6\u5DF2\u5356\u51FA/\u79FB\u52A8\u7684\u7269\u54C1\uFF0C\u5DF2\u4ECE\u9009\u62E9\u4E2D\u79FB\u9664\uFF0C\u8BF7\u91CD\u65B0\u786E\u8BA4\u540E\u518D\u63D0\u4EA4";
                    _noticeUntil = Time.unscaledTime + 6f;
                    UpdateStatus(window);
                    Log("submit aborted: dropped " + staleCount + " detached item(s)");
                    return;
                }
            }

            RagFair ragfair = GetField<RagFair>(window, "_ragfair");
            int myCount = ragfair != null ? ragfair.MyOffersCount : 0;
            int maxCount = ragfair != null ? ragfair.MaxOffersCount : 0;
            int remaining = ragfair != null ? Math.Max(0, maxCount - myCount) : 0;
            if (ragfair == null || _groups.Count > remaining)
            {
                Log("blocked by active offer quota: selectedKinds=" + _groups.Count + " myOffers=" + myCount + " maxOffers=" + maxCount + " remaining=" + remaining);
                UpdateStatus(window);
                return;
            }

            int missing = 0;
            for (int i = 0; i < _groups.Count; i++) if (_groups[i].Price <= 0) missing++;
            if (missing > 0) { UpdateStatus(window); return; }

            MethodInfo checkRestrictions = typeof(AddOfferWindow).GetMethod("CheckRestrictions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            RagfairNewOfferContext context = GetField<RagfairNewOfferContext>(window, "_offerContext");
            Item originalSelected = context != null ? context.SelectedItem : null;
            for (int i = 0; i < _groups.Count; i++)
            {
                if (checkRestrictions == null) break;
                try
                {
                    context.SelectedItem = _groups[i].Representative;
                    object result = checkRestrictions.Invoke(window, null);
                    PropertyInfo failedProperty = result.GetType().GetProperty("Failed");
                    if (failedProperty != null && failedProperty.GetValue(result, null) is bool && (bool)failedProperty.GetValue(result, null))
                    {
                        PropertyInfo errorProperty = result.GetType().GetProperty("Error");
                        object error = errorProperty != null ? errorProperty.GetValue(result, null) : null;
                        Notice("\u7B2C " + (i + 1) + " \u7C7B\u4E0D\u53EF\u4E0A\u67B6\uFF1A" + (error == null ? "restriction failed" : error.ToString()));
                        Log("check restrictions failed for kind " + (i + 1) + ": " + (error == null ? "unknown" : error.ToString()));
                        return;
                    }
                }
                catch (Exception ex) { LogError("restriction check threw: " + ex); }
            }
            if (context != null) context.SelectedItem = originalSelected;

            List<GroupPayload> payloads = new List<GroupPayload>();
            for (int i = 0; i < _groups.Count; i++)
            {
                GroupEntry entry = _groups[i];
                string tpl = CurrencyTemplateId(window, entry.Currency);
                if (string.IsNullOrEmpty(tpl))
                {
                    Notice("\u627E\u4E0D\u5230 " + entry.Currency + " \u7684\u8D27\u5E01\u6A21\u677F\uFF0C\u672A\u63D0\u4EA4\u3002");
                    return;
                }

                BarterTemplate requirement = new BarterTemplate();
                requirement._tpl = tpl;
                requirement.count = entry.Price;
                requirement.onlyFunctional = false;

                GroupPayload payload = new GroupPayload();
                payload.Entry = entry;
                payload.ItemIds = new string[entry.Items.Count];
                for (int j = 0; j < entry.Items.Count; j++) payload.ItemIds[j] = entry.Items[j].Id;
                payload.Requirements = new BarterTemplate[] { requirement };
                payloads.Add(payload);
            }

            if (MultiCurrencyPlugin.DryRunGroupedSubmit.Value)
            {
                for (int i = 0; i < payloads.Count; i++)
                {
                    GroupEntry entry = payloads[i].Entry;
                    Log("DRY-RUN grouped offer #" + (i + 1) + ": kind=" + entry.Representative.ShortName
                        + " qty=" + entry.Quantity + " currency=" + entry.Currency + " unitPrice=" + entry.Price
                        + " items=" + string.Join(",", payloads[i].ItemIds)
                        + " reqTpl=" + payloads[i].Requirements[0]._tpl);
                }
                Log("DRY-RUN grouped submit blocked; nothing sent. offers=" + payloads.Count);
                _notice = "\u5E72\u8DD1\uFF1A\u5DF2\u6821\u9A8C " + payloads.Count + " \u5F20\u8BA1\u5212\u62A5\u4EF7\u5355\uFF0C\u672C\u6B21\u6CA1\u6709\u53D1\u9001\u4EFB\u4F55\u5356\u5355\u3002";
                _noticeUntil = Time.unscaledTime + 15f;
                UpdateStatus(window);
                return;
            }

            InventoryController controller = GetField<InventoryController>(window, "_inventoryController");
            if (ragfair == null || controller == null)
            {
                Notice("\u627E\u4E0D\u5230\u62A5\u4EF7\u670D\u52A1\u6216\u5E93\u5B58\u63A7\u5236\u5668\uFF0C\u672A\u63D0\u4EA4\u3002");
                return;
            }

            for (int i = 0; i < payloads.Count; i++)
            {
                GroupPayload payload = payloads[i];
                GroupSendState state = new GroupSendState();
                state.Controller = controller;
                state.AddressByItem = new Dictionary<Item, ItemAddress>();
                for (int j = 0; j < payload.Entry.Items.Count; j++)
                {
                    Item item = payload.Entry.Items[j];
                    ItemAddress address;
                    try { address = item.Parent; }
                    catch (Exception ex)
                    {
                        LogError("grouped submit: item lost its parent: " + item.ShortName + " " + ex.Message);
                        Notice("\u7B2C " + (i + 1) + " \u7C7B\u7269\u54C1\u5DF2\u4E0D\u5728\u5E93\u5B58\u4E2D\uFF0C\u672C\u6B21\u672A\u63D0\u4EA4\uFF1B\u8BF7\u5173\u95ED\u91CD\u5F00\u540E\u91CD\u8BD5");
                        return;
                    }
                    if (address == null) continue;
                    state.AddressByItem[item] = address;
                    address.RaiseRemoveEvent(item, (CommandStatus)0, controller);
                }
                Log("sending grouped offer #" + (i + 1) + ": kind=" + payload.Entry.Representative.ShortName
                    + " qty=" + payload.Entry.Quantity + " currency=" + payload.Entry.Currency
                    + " unitPrice=" + payload.Entry.Price);
                Action callback = delegate { CompleteGroupedOffer(state); };
                ragfair.AddOffer(false, payload.ItemIds, payload.Requirements, callback);
            }
            window.Close();
        }

        private static void CompleteGroupedOffer(GroupSendState state)
        {
            try
            {
                foreach (KeyValuePair<Item, ItemAddress> pair in state.AddressByItem)
                {
                    Item item = pair.Key;
                    ItemAddress address = pair.Value;
                    // The vanilla callback compares CurrentAddress.Equals(address) without a null check.
                    // After a successful removal CurrentAddress can be null -> NullReferenceException,
                    // leaving the UI without its final remove event. Null/not-at-old-address = success.
                    ItemAddress now = item.CurrentAddress;
                    CommandStatus status = now != null && now.Equals(address) ? CommandStatus.Failed : CommandStatus.Succeed;
                    Log("grouped offer callback: item=" + item.Id + " status=" + status + " currentAddress=" + (now == null ? "null" : now.GetType().Name));
                    address.RaiseRemoveEvent(item, status, state.Controller);
                }
            }
            catch (Exception ex) { LogError("grouped offer callback failed: " + ex); }
        }

        // ---------------------------------------------------------------- container item view cleanup

        private static bool _killingOfferItemView;

        private static void OfferItemViewKillPrefix() { _killingOfferItemView = true; }
        private static void OfferItemViewKillPostfix() { _killingOfferItemView = false; }

        /// <summary>
        /// RagfairNewOfferItemView.Kill() unsubscribes and unconditionally calls
        /// _offerContext.DeselectItem(item). When the container contents window is closed, its
        /// item views are destroyed and would silently drop items the player just chose from it.
        /// Skip DeselectItem only while a view Kill is running; normal user deselection still works.
        /// </summary>
        private static bool DeselectItemPrefix(RagfairNewOfferContext __instance, Item item)
        {
            if (!_killingOfferItemView) return true;
            Log("kept selected item across view Kill: " + (item == null ? "<null>" : item.Id));
            return false;
        }
    }
}
