using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Ragfair;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace RagfairMultiCurrency.Patches
{
    /// <summary>
    /// When several different kinds are selected, shows a small pending-groups side panel.
    /// Every kind gets its own currency + unit price. On submit, one real vanilla offer is
    /// sent per kind (the game has always been one kind / one currency per offer).
    ///
    /// Safety: submitting is intercepted by an AddOfferWindow.AddOffer prefix. Only when
    /// Debug.DryRunGroupedSubmit is false does the code call RagFair.AddOffer.
    /// </summary>
    internal static class GroupedQuotesPatch
    {
        private const string PanelName = "RMC_PendingGroupsPanel";
        private const float PanelWidth = 354f;
        private const int MaxPrice = 100000000;
        private const string Prefix = "[RMC] ";

        private static readonly ECurrencyType[] CurrencyChoices = new ECurrencyType[]
        {
            ECurrencyType.RUB, ECurrencyType.USD, ECurrencyType.EUR
        };

        private static readonly string[] CurrencyGlyphs = new string[]
        {
            "\u20BD", "$", "\u20AC"
        };

        private sealed class GroupEntry
        {
            public Item Representative;
            public readonly List<Item> Items = new List<Item>();
            public int Quantity;
            public ECurrencyType Currency = ECurrencyType.RUB;
            public int Price;
            public ClickableUIText[] CurrencyChips;
            public TMP_InputField PriceInput;
            public GameObject Row;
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
        private static string _submitMessage = string.Empty;
        private static readonly List<GroupEntry> _groups = new List<GroupEntry>();
        private static RectTransform _panelRoot;
        private static TextMeshProUGUI _summaryLabel;
        private static TextMeshProUGUI _statusLabel;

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

        // ---------------------------------------------------------------- Harmony entry points

        private static void ShowPostfix(AddOfferWindow __instance)
        {
            try
            {
                _window = __instance;
                _shown = true;
                _lastSignature = string.Empty;
                _submitMessage = string.Empty;
                _groups.Clear();
                DestroyPanel();
                Log("grouped quote side panel armed");
            }
            catch (Exception ex) { LogError("grouped show failed: " + ex); }
        }

        private static void ClosePrefix(AddOfferWindow __instance)
        {
            try
            {
                if (!ReferenceEquals(__instance, _window)) return;
                _shown = false;
                _lastSignature = string.Empty;
                _groups.Clear();
                DestroyPanel();
            }
            catch (Exception ex) { LogError("grouped close failed: " + ex); }
        }

        private static void UpdatePostfix(AddOfferWindow __instance)
        {
            try
            {
                if (!_shown || !ReferenceEquals(__instance, _window)) return;
                if (!MultiCurrencyPlugin.Enabled.Value || !MultiCurrencyPlugin.GroupedQuotes.Value)
                {
                    if (_panelRoot != null) DestroyPanel();
                    if (_groups.Count > 0) _groups.Clear();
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
                if (signature == _lastSignature) return;
                _lastSignature = signature;

                if (selected.Count == 0)
                {
                    _groups.Clear();
                    DestroyPanel();
                    return;
                }

                BuildGroups(selected);
                if (_groups.Count < 2)
                {
                    // Single-kind selection keeps the original add-offer UI exactly as before.
                    DestroyPanel();
                    return;
                }

                _submitMessage = string.Empty;
                RebuildPanel(__instance);
                UpdateStatus(__instance);
            }
            catch (Exception ex) { LogError("grouped update failed: " + ex); }
        }

        private static bool AddOfferPrefix(AddOfferWindow __instance)
        {
            if (!_shown || !ReferenceEquals(__instance, _window)) return true;
            if (!MultiCurrencyPlugin.Enabled.Value || !MultiCurrencyPlugin.GroupedQuotes.Value) return true;
            if (_groups.Count < 2) return true;

            try
            {
                SubmitGrouped(__instance);
            }
            catch (Exception ex) { LogError("grouped submit failed: " + ex); }
            return false; // never let vanilla run its IsAllSelectedItemSame rejection (or a wrong single offer)
        }

        // ---------------------------------------------------------------- selection sync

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
                next.Add(found);
            }

            // Reset the state that is recomputed from the current selection; keep Price/Currency.
            for (int i = 0; i < next.Count; i++)
            {
                GroupEntry g = next[i];
                g.Items.Clear();
                g.Quantity = 0;
                g.CurrencyChips = null;
                g.PriceInput = null;
                g.Row = null;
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

        // ---------------------------------------------------------------- sidebar UI

        private static void PlaceTopLeft(RectTransform rt, float x, float y, float width, float height)
        {
            rt.anchorMin = rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, -y);
            rt.sizeDelta = new Vector2(width, height);
        }

        private static TextMeshProUGUI CloneText(TextMeshProUGUI template, Transform parent, string name)
        {
            TextMeshProUGUI text = UnityEngine.Object.Instantiate<TextMeshProUGUI>(template, parent, false);
            text.name = name;
            text.raycastTarget = false;
            return text;
        }

        private static ClickableUIText FindClickableTemplate(AddOfferWindow window)
        {
            ClickableUIText[] all = window.GetComponentsInChildren<ClickableUIText>(true);
            for (int i = 0; i < all.Length; i++)
            {
                ClickableUIText c = all[i];
                if (c != null && c.name != null && c.name.StartsWith("RMC_Header_", StringComparison.Ordinal)) return c;
            }
            ItemMarketPricesPanel panel = window.GetComponentInChildren<ItemMarketPricesPanel>(true);
            return panel != null ? panel._lowestLabel : null;
        }

        private static void RebuildPanel(AddOfferWindow window)
        {
            DestroyPanel();

            Transform inner = window.transform.Find("Inner");
            if (inner == null) { LogError("grouped panel: Inner not found"); return; }

            TextMeshProUGUI titleTemplate = GetField<TextMeshProUGUI>(window, "_categoryLabel");
            RequirementView rubView = GetField<RequirementView>(window, "_rubRequirementView");
            ClickableUIText clickTemplate = FindClickableTemplate(window);
            if (titleTemplate == null || rubView == null || rubView._inputField == null || clickTemplate == null)
            {
                LogError("grouped panel: missing UI templates");
                return;
            }

            float height = 50f + _groups.Count * 70f + 62f;
            GameObject rootObject = new GameObject(PanelName, typeof(RectTransform));
            RectTransform root = rootObject.GetComponent<RectTransform>();
            root.SetParent(inner, false);
            root.anchorMin = root.anchorMax = new Vector2(1f, 0.5f);
            root.pivot = new Vector2(0f, 0.5f);
            root.anchoredPosition = new Vector2(14f, 0f);
            root.sizeDelta = new Vector2(PanelWidth, height);
            LayoutElement layout = rootObject.AddComponent<LayoutElement>();
            layout.ignoreLayout = true;
            Image bg = rootObject.AddComponent<Image>();
            bg.color = new Color(0.055f, 0.061f, 0.070f, 0.985f);
            bg.raycastTarget = true;
            CanvasGroup canvasGroup = rootObject.AddComponent<CanvasGroup>();
            canvasGroup.interactable = true;
            canvasGroup.blocksRaycasts = true;
            rootObject.transform.SetAsLastSibling();
            _panelRoot = root;

            TextMeshProUGUI title = CloneText(titleTemplate, root, "RMC_PendingTitle");
            PlaceTopLeft(title.rectTransform, 12f, 7f, PanelWidth - 24f, 25f);
            title.text = "\u5F85\u4E0A\u67B6 \u00B7 \u5206\u7EC4\u62A5\u4EF7";
            title.fontSize = 18f;
            title.enableWordWrapping = false;
            title.alignment = TextAlignmentOptions.Left;
            title.color = new Color(0.95f, 0.93f, 0.85f, 1f);

            TextMeshProUGUI subtitle = CloneText(titleTemplate, root, "RMC_PendingSubtitle");
            PlaceTopLeft(subtitle.rectTransform, 12f, 29f, PanelWidth - 24f, 18f);
            subtitle.text = "\u6BCF\u7C7B\u72EC\u7ACB\u9009\u8D27\u5E01 / \u586B\u5355\u4EF7 \u00B7 \u63D0\u4EA4\u540E\u5404\u53D1\u4E00\u5F20\u62A5\u4EF7\u5355";
            subtitle.fontSize = 11f;
            subtitle.enableWordWrapping = false;
            subtitle.alignment = TextAlignmentOptions.Left;
            subtitle.color = new Color(0.62f, 0.66f, 0.71f, 1f);

            for (int i = 0; i < _groups.Count; i++)
            {
                GroupEntry entry = _groups[i];
                GameObject rowObject = new GameObject("RMC_GroupRow_" + i, typeof(RectTransform));
                RectTransform rowRect = rowObject.GetComponent<RectTransform>();
                rowRect.SetParent(root, false);
                PlaceTopLeft(rowRect, 8f, 50f + i * 70f, PanelWidth - 16f, 66f);
                Image rowBg = rowObject.AddComponent<Image>();
                rowBg.color = new Color(0.105f, 0.115f, 0.130f, 0.96f);
                rowBg.raycastTarget = true;
                entry.Row = rowObject;

                TextMeshProUGUI label = CloneText(titleTemplate, rowRect, "RMC_GroupLabel_" + i);
                PlaceTopLeft(label.rectTransform, 8f, 3f, 250f, 24f);
                string displayName = entry.Representative.ShortName;
                try { displayName = entry.Representative.ShortName.Localized(null); }
                catch (Exception) { }
                label.text = displayName;
                label.fontSize = 15f;
                label.enableWordWrapping = false;
                label.alignment = TextAlignmentOptions.Left;
                label.color = new Color(0.91f, 0.90f, 0.83f, 1f);

                TextMeshProUGUI count = CloneText(titleTemplate, rowRect, "RMC_GroupCount_" + i);
                PlaceTopLeft(count.rectTransform, 256f, 3f, 78f, 24f);
                count.text = "\u00D7" + entry.Quantity.ToString(CultureInfo.InvariantCulture);
                count.fontSize = 15f;
                count.enableWordWrapping = false;
                count.alignment = TextAlignmentOptions.Right;
                count.color = new Color(0.72f, 0.76f, 0.80f, 1f);

                entry.CurrencyChips = new ClickableUIText[CurrencyChoices.Length];
                for (int j = 0; j < CurrencyChoices.Length; j++)
                {
                    ClickableUIText chip = UnityEngine.Object.Instantiate<ClickableUIText>(clickTemplate, rowRect, false);
                    chip.name = "RMC_GroupCurrency_" + i + "_" + j;
                    chip.gameObject.SetActive(true);
                    RectTransform chipRect = chip.GetComponent<RectTransform>();
                    PlaceTopLeft(chipRect, 7f + j * 25f, 32f, 23f, 25f);
                    chip._textMessage.fontSize = 16f;
                    chip._textMessage.alignment = TextAlignmentOptions.Center;
                    chip._textMessage.enableWordWrapping = false;
                    entry.CurrencyChips[j] = chip;
                }

                ValidationInputField field = UnityEngine.Object.Instantiate<ValidationInputField>(rubView._inputField, rowRect, false);
                field.name = "RMC_GroupPrice_" + i;
                field.gameObject.SetActive(true);
                PlaceTopLeft(field.GetComponent<RectTransform>(), 86f, 30f, PanelWidth - 16f - 86f - 8f, 30f);
                field.onValueChanged.RemoveAllListeners();
                field.onEndEdit.RemoveAllListeners();
                field.contentType = TMP_InputField.ContentType.IntegerNumber;
                field.characterLimit = 9;
                if (field.textComponent != null) field.textComponent.fontSize = 14f;
                TMP_Text placeholder = field.placeholder as TMP_Text;
                if (placeholder != null)
                {
                    placeholder.text = "\u5355\u4EF7";
                    placeholder.fontSize = 12f;
                }
                field.text = entry.Price > 0 ? entry.Price.ToString(CultureInfo.InvariantCulture) : string.Empty;
                GroupEntry captured = entry;
                field.onValueChanged.AddListener(delegate(string value) { OnPriceChanged(captured, value); });
                field.onEndEdit.AddListener(delegate(string value) { OnPriceEndEdit(captured); });
                entry.PriceInput = field;

                RefreshCurrencyChips(entry);
            }

            float footerTop = 50f + _groups.Count * 70f + 2f;
            _summaryLabel = CloneText(titleTemplate, root, "RMC_PendingSummary");
            PlaceTopLeft(_summaryLabel.rectTransform, 12f, footerTop, PanelWidth - 24f, 20f);
            _summaryLabel.fontSize = 12f;
            _summaryLabel.enableWordWrapping = false;
            _summaryLabel.alignment = TextAlignmentOptions.Left;
            _summaryLabel.color = new Color(0.64f, 0.68f, 0.73f, 1f);

            _statusLabel = CloneText(titleTemplate, root, "RMC_PendingStatus");
            PlaceTopLeft(_statusLabel.rectTransform, 12f, footerTop + 21f, PanelWidth - 24f, 30f);
            _statusLabel.fontSize = 11f;
            _statusLabel.enableWordWrapping = true;
            _statusLabel.alignment = TextAlignmentOptions.TopLeft;
            _statusLabel.color = new Color(0.95f, 0.80f, 0.45f, 1f);

            Log("grouped panel built; kinds=" + _groups.Count);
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
            _summaryLabel = null;
            _statusLabel = null;
            for (int i = 0; i < _groups.Count; i++)
            {
                _groups[i].CurrencyChips = null;
                _groups[i].PriceInput = null;
                _groups[i].Row = null;
            }
        }

        private static void RefreshCurrencyChips(GroupEntry entry)
        {
            if (entry == null || entry.CurrencyChips == null) return;
            for (int j = 0; j < entry.CurrencyChips.Length && j < CurrencyChoices.Length; j++)
            {
                ClickableUIText chip = entry.CurrencyChips[j];
                if (chip == null) continue;
                ECurrencyType currency = CurrencyChoices[j];
                string glyph = CurrencyGlyphs[j];
                string text = currency == entry.Currency
                    ? "<color=#FFD54A><b>" + glyph + "</b></color>"
                    : "<color=#8792A2>" + glyph + "</color>";
                GroupEntry capturedEntry = entry;
                ECurrencyType capturedCurrency = currency;
                chip.SetText(
                    text,
                    new Action<PointerEventData>(delegate(PointerEventData data) { SelectCurrency(capturedEntry, capturedCurrency); }),
                    new Action<string>(delegate(string link) { }));
            }
        }

        private static void SelectCurrency(GroupEntry entry, ECurrencyType currency)
        {
            entry.Currency = currency;
            _submitMessage = string.Empty;
            RefreshCurrencyChips(entry);
            UpdateStatus(_window);
        }

        private static int ParsePrice(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return 0;
            long value = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c < '0' || c > '9') continue;
                value = value * 10 + (c - '0');
                if (value >= MaxPrice) return MaxPrice;
            }
            return (int)value;
        }

        private static void OnPriceChanged(GroupEntry entry, string raw)
        {
            entry.Price = ParsePrice(raw);
            _submitMessage = string.Empty;
            UpdateStatus(_window);
        }

        private static void OnPriceEndEdit(GroupEntry entry)
        {
            if (entry == null || entry.PriceInput == null) return;
            entry.PriceInput.SetTextWithoutNotify(entry.Price > 0 ? entry.Price.ToString(CultureInfo.InvariantCulture) : string.Empty);
            UpdateStatus(_window);
        }

        private static void UpdateStatus(AddOfferWindow window)
        {
            if (window == null) return;
            int missing = 0;
            int total = 0;
            for (int i = 0; i < _groups.Count; i++)
            {
                if (_groups[i].Price <= 0) missing++;
                total += _groups[i].Quantity;
            }

            bool ready = _groups.Count >= 2 && missing == 0;
            DefaultUIButton button = GetField<DefaultUIButton>(window, "_addOfferButton");
            if (button != null) button.Interactable = ready;

            if (_summaryLabel != null)
            {
                _summaryLabel.text = "\u5F85\u4E0A\u67B6 \u00B7 " + _groups.Count + " \u7C7B / " + total + " \u4EF6 \u00B7 \u63D0\u4EA4\u540E\u62C6\u6210 " + _groups.Count + " \u5F20\u72EC\u7ACB\u62A5\u4EF7\u5355";
            }

            if (_statusLabel != null)
            {
                if (!string.IsNullOrEmpty(_submitMessage)) _statusLabel.text = _submitMessage;
                else if (missing > 0) _statusLabel.text = "\u8FD8\u5DEE " + missing + " \u7EC4\u672A\u586B\u5355\u4EF7\uFF0C\u586B\u6EE1\u540E\u624D\u80FD\u63D0\u4EA4\u3002";
                else _statusLabel.text = "\u5DF2\u5C31\u7EEA\uFF1A\u70B9\u4E0B\u65B9\u63D0\u4EA4\u4F1A\u6309\u7C7B\u62C6\u6210 " + _groups.Count + " \u5F20\u72EC\u7ACB\u62A5\u4EF7\u5355\u3002";
            }
        }

        // ---------------------------------------------------------------- submission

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

        private static void SubmitGrouped(AddOfferWindow window)
        {
            if (_groups.Count < 2) return;

            int missing = 0;
            for (int i = 0; i < _groups.Count; i++) if (_groups[i].Price <= 0) missing++;
            if (missing > 0)
            {
                _submitMessage = "\u8FD8\u5DEE " + missing + " \u7EC4\u5355\u4EF7\uFF0C\u672A\u63D0\u4EA4\u4EFB\u4F55\u62A5\u4EF7\u5355\u3002";
                UpdateStatus(window);
                return;
            }

            // Native per-template restrictions. SelectedItem is read by CheckRestrictions itself.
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
                        _submitMessage = "\u7B2C " + (i + 1) + " \u7EC4\u4E0D\u53EF\u4E0A\u67B6\uFF1A" + (error == null ? "restriction failed" : error.ToString());
                        Log("check restrictions failed for kind " + (i + 1) + ": " + _submitMessage);
                        UpdateStatus(window);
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
                    _submitMessage = "\u627E\u4E0D\u5230 " + entry.Currency + " \u7684\u8D27\u5E01\u6A21\u677F\uFF0C\u672A\u63D0\u4EA4\u3002";
                    UpdateStatus(window);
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
                _submitMessage = "\u5E72\u8DD1\uFF1A\u5DF2\u6821\u9A8C " + payloads.Count + " \u5F20\u8BA1\u5212\u62A5\u4EF7\u5355\uFF0C\u672C\u6B21\u6CA1\u6709\u53D1\u9001\u4EFB\u4F55\u5356\u5355\u3002";
                UpdateStatus(window);
                Log("DRY-RUN grouped submit blocked; nothing sent. offers=" + payloads.Count);
                return;
            }

            RagFair ragfair = GetField<RagFair>(window, "_ragfair");
            InventoryController controller = GetField<InventoryController>(window, "_inventoryController");
            if (ragfair == null || controller == null)
            {
                _submitMessage = "\u627E\u4E0D\u5230\u62A5\u4EF7\u670D\u52A1\u6216\u5E93\u5B58\u63A7\u5236\u5668\uFF0C\u672A\u63D0\u4EA4\u3002";
                UpdateStatus(window);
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
                    ItemAddress address = item.Parent;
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
                    int status = item.CurrentAddress.Equals(address) ? 2 : 1;
                    address.RaiseRemoveEvent(item, (CommandStatus)status, state.Controller);
                }
            }
            catch (Exception ex) { LogError("grouped offer callback failed: " + ex); }
        }

    }
}
