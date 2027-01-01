using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Ragfair;
using TMPro;
using UnityEngine;

namespace RagfairMultiCurrency.Patches
{
    internal static partial class MarketPricesPanelPatch
    {
        // Live same-currency reference prices.
        // The vanilla callback only arrives on success (CG_GetMarketPrices ignores failed results),
        // so the vanilla result is only ever a fallback base here and gets its own 8 second deadline.
        private const int LivePageLimit = 200;
        private const double LiveTimeoutSeconds = 8.0;
        private const int LiveMaxPages = 1000;

        private enum LivePhase
        {
            Loading,
            AwaitingVanilla,
            Live,
            Fallback,
            Failed,
            NoData
        }

        private sealed class LiveCurrencyState
        {
            public LivePhase Phase;
            public int Attempt;
            public double Min;
            public double Avg;
            public double Max;
            public int Eligible;
            public LiveFetch Fetch;
        }

        private sealed class LiveFetch
        {
            public int Row;
            public int CurrencyFilter;
            public ECurrencyType Currency;
            public int Attempt;
            public int NextPage;
            public int Requests;
            public int RawCount;
            public int ReportedCount;
            public DateTime DeadlineUtc;
            public readonly List<Offer> Offers = new List<Offer>();
            public Task<Result<OffersList>> Pending;
        }

        private sealed class LivePanelState
        {
            public ItemMarketPricesPanel Panel;
            public AddOfferWindow Window;
            public IEftSession Session;
            public string ProfileId;
            public string Template;
            public int Generation;
            public DateTime StartedUtc;
            public bool VanillaReady;
            public float VanillaMin;
            public float VanillaAvg;
            public float VanillaMax;
            public readonly LiveCurrencyState[] Currencies = new LiveCurrencyState[3];
        }

        private static readonly Dictionary<ItemMarketPricesPanel, LivePanelState> _liveByPanel =
            new Dictionary<ItemMarketPricesPanel, LivePanelState>();
        private static readonly Dictionary<AddOfferWindow, LivePanelState> _liveByWindow =
            new Dictionary<AddOfferWindow, LivePanelState>();

        private static readonly ECurrencyType[] LiveRowOrder = new ECurrencyType[]
        {
            ECurrencyType.RUB,
            ECurrencyType.USD,
            ECurrencyType.EUR
        };

        // The server's currency filter is NOT ECurrencyType: 1=RUB, 2=USD, 3=EUR.
        private static readonly int[] LiveCurrencyFilters = new int[] { 1, 2, 3 };

        private static bool IsLivePricingMode()
        {
            if (MultiCurrencyPlugin.PricingMode == null) return true;
            return !string.Equals(MultiCurrencyPlugin.PricingMode.Value, "ConfigOnly", StringComparison.OrdinalIgnoreCase);
        }

        private static void LiveLog(string text)
        {
            if (MultiCurrencyPlugin.Log != null && MultiCurrencyPlugin.LogPrices.Value)
                MultiCurrencyPlugin.Log.LogInfo("[RMC][live] " + text);
        }

        private static string LiveNum(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string LiveCurrencyName(int row)
        {
            // Row order: RUB, USD, EUR.
            if (row == 0) return "RUB";
            if (row == 1) return "USD";
            return "EUR";
        }

        private static bool IsLiveCurrent(LivePanelState state)
        {
            if (state == null || state.Panel == null || state.Generation < 0) return false;
            LivePanelState current;
            if (!_liveByPanel.TryGetValue(state.Panel, out current) || !ReferenceEquals(current, state)) return false;
            int seq;
            return _priceRequestSeq.TryGetValue(state.Panel, out seq) && seq == state.Generation;
        }

        private static void RemoveLiveMappings(LivePanelState state)
        {
            if (state == null) return;
            LivePanelState current;
            if (state.Panel != null && _liveByPanel.TryGetValue(state.Panel, out current) && ReferenceEquals(current, state))
                _liveByPanel.Remove(state.Panel);
            if (state.Window != null && _liveByWindow.TryGetValue(state.Window, out current) && ReferenceEquals(current, state))
                _liveByWindow.Remove(state.Window);
            state.Generation = -1;
        }

        /// <summary>Called from UpdatePricesPrefix for every template price request.</summary>
        private static void LivePricesOnRequest(ItemMarketPricesPanel panel, string template, int seq)
        {
            try
            {
                LivePanelState old;
                if (_liveByPanel.TryGetValue(panel, out old)) RemoveLiveMappings(old);

                if (!MultiCurrencyPlugin.Enabled.Value) return;
                if (!IsLivePricingMode()) return;
                if (string.IsNullOrEmpty(template)) return;

                AddOfferWindow window = panel.GetComponentInParent<AddOfferWindow>();
                if (window == null) return;

                RagFair ragfair = GetFieldValue<RagFair>(panel, "_ragfair");
                if (ragfair == null)
                {
                    LiveLog("no RagFair on panel; live request skipped");
                    return;
                }

                IEftSession session = ragfair._tradingSession;
                if (session == null)
                {
                    LiveLog("no trading session; live request skipped");
                    return;
                }

                LivePanelState state = new LivePanelState();
                state.Panel = panel;
                state.Window = window;
                state.Session = session;
                state.ProfileId = ragfair._profile == null ? null : ragfair._profile.ProfileId;
                state.Template = template;
                state.Generation = seq;
                state.StartedUtc = DateTime.UtcNow;
                for (int row = 0; row < 3; row++)
                {
                    state.Currencies[row] = new LiveCurrencyState();
                    state.Currencies[row].Phase = LivePhase.Loading;
                }

                _liveByPanel[panel] = state;
                _liveByWindow[window] = state;
                _boundWindow = window;

                LiveLog("request tpl=" + template + " gen=" + seq + " starting RUB/USD/EUR");
                for (int row = 0; row < 3; row++) StartLiveFetch(state, row);
            }
            catch (Exception ex)
            {
                if (MultiCurrencyPlugin.Log != null)
                    MultiCurrencyPlugin.Log.LogError("[RMC][live] request setup failed: " + ex);
            }
        }

        /// <summary>Called from the vanilla CG_UpdatePrices postfix while a live state exists.</summary>
        private static bool LiveRecordVanilla(ItemMarketPricesPanel panel, ItemMarketPrices result)
        {
            LivePanelState state;
            if (!_liveByPanel.TryGetValue(panel, out state) || !IsLiveCurrent(state)) return false;

            state.VanillaReady = true;
            state.VanillaMin = result.min;
            state.VanillaAvg = result.avg;
            state.VanillaMax = result.max;
            LiveLog("vanilla tpl=" + state.Template + " min/avg/max=" +
                LiveNum(state.VanillaMin) + "/" + LiveNum(state.VanillaAvg) + "/" + LiveNum(state.VanillaMax));

            for (int row = 0; row < 3; row++)
            {
                LiveCurrencyState cs = state.Currencies[row];
                if (cs == null) continue;
                if (cs.Phase == LivePhase.AwaitingVanilla || cs.Phase == LivePhase.NoData)
                    ApplyLiveVanilla(state, row);
            }
            return true;
        }

        /// <summary>Called on Show before any price request and on Close. Invalidates in-flight work.</summary>
        internal static void LiveInvalidateWindow(AddOfferWindow window)
        {
            if (window == null) return;
            LivePanelState state;
            if (!_liveByWindow.TryGetValue(window, out state)) return;

            _liveByWindow.Remove(window);
            if (state.Panel != null) _liveByPanel.Remove(state.Panel);

            int seq;
            if (state.Panel != null && _priceRequestSeq.TryGetValue(state.Panel, out seq))
                _priceRequestSeq[state.Panel] = seq + 1;

            state.Generation = -1;
            LiveLog("state invalidated (show/close)");
        }

        private static void StartLiveFetch(LivePanelState state, int row)
        {
            if (!IsLiveCurrent(state)) return;
            LiveCurrencyState cs = state.Currencies[row];
            cs.Attempt++;
            cs.Phase = LivePhase.Loading;
            cs.Min = 0; cs.Avg = 0; cs.Max = 0; cs.Eligible = 0;

            LiveFetch fs = new LiveFetch();
            fs.Row = row;
            fs.CurrencyFilter = LiveCurrencyFilters[row];
            fs.Currency = LiveRowOrder[row];
            fs.Attempt = cs.Attempt;
            fs.DeadlineUtc = DateTime.UtcNow.AddSeconds(LiveTimeoutSeconds);
            cs.Fetch = fs;

            RenderLiveRow(state, row);
            IssueLivePage(state, fs);
        }

        private static void IssueLivePage(LivePanelState state, LiveFetch fs)
        {
            if (!IsLiveCurrent(state)) return;
            LiveCurrencyState cs = state.Currencies[fs.Row];
            if (cs == null || fs.Attempt != cs.Attempt) return;

            if (DateTime.UtcNow >= fs.DeadlineUtc)
            {
                FailLiveCurrency(state, fs.Row, "timeout after 8s");
                return;
            }
            if (fs.Requests >= LiveMaxPages)
            {
                FailLiveCurrency(state, fs.Row, "page guard hit after " + fs.Requests + " requests");
                return;
            }

            Task<Result<OffersList>> task;
            try
            {
                task = state.Session.GetOffers(
                    page: fs.NextPage,
                    limit: LivePageLimit,
                    sortType: 0,
                    direction: false,
                    currency: fs.CurrencyFilter,
                    priceFrom: 0,
                    priceTo: 0,
                    quantityFrom: 0,
                    quantityTo: 0,
                    conditionFrom: 0,
                    conditionTo: 0,
                    oneHourExpiration: false,
                    removeBartering: true,
                    offerOwnerType: 0,
                    onlyFunctional: false,
                    handbookId: state.Template,
                    linkedSearchId: null,
                    neededSearchId: null,
                    buildItems: new Dictionary<string, int>(),
                    buildCount: 0,
                    updateOfferCount: false);
            }
            catch (Exception ex)
            {
                FailLiveCurrency(state, fs.Row, "GetOffers threw " + ex.GetType().Name + ": " + ex.Message);
                return;
            }

            if (task == null)
            {
                FailLiveCurrency(state, fs.Row, "GetOffers returned a null task");
                return;
            }

            fs.Pending = task;
            fs.Requests++;
            ObserveLiveTaskFault(task);
            LiveLog("request tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row) +
                " page=" + fs.NextPage + " limit=" + LivePageLimit + " attempt=" + fs.Attempt);
        }

        /// <summary>Main-thread pump, called from AddOfferWindow.Update postfix once per frame.</summary>
        internal static void PumpLivePrices(AddOfferWindow window)
        {
            try
            {
                LivePanelState state;
                if (window == null || !_liveByWindow.TryGetValue(window, out state)) return;
                if (!IsLiveCurrent(state)) return;
                if (!MultiCurrencyPlugin.Enabled.Value) return;
                if (!IsLivePricingMode()) return;

                DateTime now = DateTime.UtcNow;
                for (int row = 0; row < 3; row++)
                {
                    LiveCurrencyState cs = state.Currencies[row];
                    if (cs == null) continue;

                    if (cs.Phase == LivePhase.Loading)
                    {
                        LiveFetch fs = cs.Fetch;
                        if (fs == null)
                        {
                            FailLiveCurrency(state, row, "no fetch state for loading row");
                            continue;
                        }
                        if (now >= fs.DeadlineUtc)
                        {
                            FailLiveCurrency(state, row, "timeout after 8s");
                            continue;
                        }
                        Task<Result<OffersList>> pending = fs.Pending;
                        if (pending != null && pending.IsCompleted) HandleLivePage(state, fs);
                    }
                    else if (cs.Phase == LivePhase.AwaitingVanilla)
                    {
                        if (!state.VanillaReady &&
                            (now - state.StartedUtc).TotalSeconds >= LiveTimeoutSeconds)
                        {
                            cs.Phase = LivePhase.NoData;
                            cs.Min = 0; cs.Avg = 0; cs.Max = 0; cs.Eligible = 0;
                            LiveLog("nodata tpl=" + state.Template + " cur=" + LiveCurrencyName(row) +
                                " reason=no-offers-and-vanilla-unavailable");
                            RenderLiveRow(state, row);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (MultiCurrencyPlugin.Log != null)
                    MultiCurrencyPlugin.Log.LogError("[RMC][live] pump failed: " + ex);
            }
        }

        private static void ObserveLiveTaskFault(Task task)
        {
            task.ContinueWith(
                delegate(Task t) { AggregateException ignored = t.Exception; if (ignored == null) return; },
                System.Threading.CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        private static string DescribeLiveTaskFault(Task task)
        {
            if (task.IsCanceled) return "canceled";
            AggregateException agg = task.Exception;
            if (agg == null) return "unknown task error";
            Exception inner = agg.GetBaseException();
            return inner.GetType().Name + ": " + inner.Message;
        }

        private static void HandleLivePage(LivePanelState state, LiveFetch fs)
        {
            if (!IsLiveCurrent(state)) return;
            LiveCurrencyState cs = state.Currencies[fs.Row];
            if (cs == null || fs.Attempt != cs.Attempt) return;

            Task<Result<OffersList>> task = fs.Pending;
            fs.Pending = null;
            if (task == null) return;

            if (task.IsCanceled) { FailLiveCurrency(state, fs.Row, "canceled"); return; }
            if (task.IsFaulted) { FailLiveCurrency(state, fs.Row, DescribeLiveTaskFault(task)); return; }

            Result<OffersList> result;
            try
            {
                result = task.Result;
            }
            catch (Exception ex)
            {
                FailLiveCurrency(state, fs.Row, ex.GetType().Name + ": " + ex.Message);
                return;
            }

            if (result.Failed)
            {
                FailLiveCurrency(state, fs.Row, "server error " + result.ErrorCode + ": " + result.Error);
                return;
            }

            OffersList list = result.Value;
            if (list == null)
            {
                FailLiveCurrency(state, fs.Row, "null OffersList on a successful result");
                return;
            }

            Offer[] pageOffers = list.offers ?? new Offer[0];
            fs.ReportedCount = list.offersCount;
            int got = pageOffers.Length;
            for (int i = 0; i < got; i++)
            {
                if (pageOffers[i] != null) fs.Offers.Add(pageOffers[i]);
            }
            fs.RawCount += got;

            LiveLog("page tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row) +
                " page=" + fs.NextPage + " got=" + got + " cumulative=" + fs.RawCount +
                " offersCount=" + fs.ReportedCount);

            if (got == 0 || fs.RawCount >= fs.ReportedCount)
            {
                FinishLiveFetch(state, fs);
                return;
            }

            fs.NextPage++;
            IssueLivePage(state, fs);
        }

        private static void FinishLiveFetch(LivePanelState state, LiveFetch fs)
        {
            LiveCurrencyState cs = state.Currencies[fs.Row];
            cs.Fetch = null;

            int eligible = 0;
            double sum = 0;
            double min = double.MaxValue;
            double max = 0;

            for (int i = 0; i < fs.Offers.Count; i++)
            {
                Offer offer = fs.Offers[i];
                if (offer == null) continue;
                try
                {
                    // EMemberCategory is a [Flags] enum: Trader is bit 4, not an equality value.
                    if ((offer.MemberType & global::EMemberCategory.Trader) != 0) continue;
                    if (offer.User == null) continue;
                    string userId = offer.User.Id.ToString();
                    if (state.ProfileId != null && string.Equals(userId, state.ProfileId, StringComparison.Ordinal)) continue;
                    if (!offer.OnlyMoney) continue;
                    if (offer.MoneyType != fs.Currency) continue;

                    IExchangeRequirement[] reqs = offer.Requirements;
                    if (reqs == null || reqs.Length == 0) continue;

                    double unit = reqs[0].PreciseCount;
                    if (offer.SellInOnePiece)
                    {
                        int quantity = offer.Quantity;
                        if (quantity <= 0) continue;
                        unit = unit / quantity;
                    }
                    if (double.IsNaN(unit) || double.IsInfinity(unit) || unit <= 0) continue;

                    eligible++;
                    sum += unit;
                    if (unit < min) min = unit;
                    if (unit > max) max = unit;
                }
                catch (Exception ex)
                {
                    LiveLog("offer skipped tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row) + ": " + ex.Message);
                }
            }

            cs.Eligible = eligible;
            if (eligible > 0)
            {
                cs.Phase = LivePhase.Live;
                cs.Min = min;
                cs.Avg = sum / eligible;
                cs.Max = max;
                LiveLog("result tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row) +
                    " offersCount=" + fs.ReportedCount + " got=" + fs.Offers.Count + " eligible=" + eligible +
                    " min=" + LiveNum(min) + " avg=" + LiveNum(cs.Avg) + " max=" + LiveNum(max));
                RenderLiveRow(state, fs.Row);
            }
            else
            {
                cs.Min = 0; cs.Avg = 0; cs.Max = 0;
                LiveLog("result tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row) +
                    " offersCount=" + fs.ReportedCount + " got=" + fs.Offers.Count + " eligible=0");
                if (state.VanillaReady)
                {
                    ApplyLiveVanilla(state, fs.Row);
                }
                else
                {
                    cs.Phase = LivePhase.AwaitingVanilla;
                    RenderLiveRow(state, fs.Row);
                    LiveLog("awaiting vanilla fallback tpl=" + state.Template + " cur=" + LiveCurrencyName(fs.Row));
                }
            }
        }

        private static void ApplyLiveVanilla(LivePanelState state, int row)
        {
            LiveCurrencyState cs = state.Currencies[row];
            string cur = LiveCurrencyName(row);

            if (!state.VanillaReady) return;

            float vMin = state.VanillaMin;
            float vAvg = state.VanillaAvg;
            float vMax = state.VanillaMax;

            if (vMin <= 0f && vAvg <= 0f && vMax <= 0f)
            {
                cs.Phase = LivePhase.NoData;
                cs.Min = 0; cs.Avg = 0; cs.Max = 0;
                LiveLog("nodata tpl=" + state.Template + " cur=" + cur + " reason=no-offers-and-vanilla-zero");
                RenderLiveRow(state, row);
                return;
            }

            double rate = 1.0;
            if (row == 1) rate = MultiCurrencyPlugin.UsdRate.Value;
            else if (row == 2) rate = MultiCurrencyPlugin.EurRate.Value;
            if (rate <= 0)
            {
                cs.Phase = LivePhase.NoData;
                cs.Min = 0; cs.Avg = 0; cs.Max = 0;
                LiveLog("nodata tpl=" + state.Template + " cur=" + cur + " reason=invalid-rate");
                RenderLiveRow(state, row);
                return;
            }

            cs.Phase = LivePhase.Fallback;
            cs.Min = vMin / rate;
            cs.Avg = vAvg / rate;
            cs.Max = vMax / rate;
            LiveLog("fallback tpl=" + state.Template + " cur=" + cur + " reason=no-offers vanilla=" +
                LiveNum(vMin) + "/" + LiveNum(vAvg) + "/" + LiveNum(vMax) + " rate=" + LiveNum(rate) +
                " -> " + LiveNum(cs.Min) + "/" + LiveNum(cs.Avg) + "/" + LiveNum(cs.Max));
            RenderLiveRow(state, row);
        }

        private static void FailLiveCurrency(LivePanelState state, int row, string reason)
        {
            if (!IsLiveCurrent(state)) return;
            LiveCurrencyState cs = state.Currencies[row];
            if (cs == null) return;
            cs.Phase = LivePhase.Failed;
            cs.Min = 0; cs.Avg = 0; cs.Max = 0; cs.Eligible = 0;
            cs.Fetch = null;
            LiveLog("failed tpl=" + state.Template + " cur=" + LiveCurrencyName(row) + " error=" + reason);
            RenderLiveRow(state, row);
        }

        private static void RetryLiveCurrency(LivePanelState state, int row)
        {
            if (!IsLiveCurrent(state)) return;
            if (!MultiCurrencyPlugin.Enabled.Value || !IsLivePricingMode()) return;
            LiveCurrencyState cs = state.Currencies[row];
            if (cs == null || cs.Phase != LivePhase.Failed) return;
            LiveLog("retry tpl=" + state.Template + " cur=" + LiveCurrencyName(row));
            StartLiveFetch(state, row);
        }

        private static void RenderLiveRow(LivePanelState state, int row)
        {
            if (state == null || state.Window == null || state.Panel == null) return;
            if (row < 0 || row >= 3) return;
            LiveCurrencyState cs = state.Currencies[row];
            if (cs == null) return;

            AddOfferWindow window = state.Window;
            ItemMarketPricesPanel panel = state.Panel;
            ECurrencyType currency = LiveRowOrder[row];

            _boundWindow = window;
            List<RequirementView> views = GetAllRequirementViews(window);
            RequirementView view = FindInList(views, currency);
            if (view == null) return;

            ClickableUIText[] cells = EnsureRowCells(view, currency);
            if (cells == null) return;
            if (row == 0) EnsureHeader(view, panel);

            if (cs.Phase == LivePhase.Loading || cs.Phase == LivePhase.AwaitingVanilla)
            {
                ApplyLiveStatusRow(cells, row, "\u67E5\u8BE2\u4E2D\u2026", "#9AA4B2");
                return;
            }
            if (cs.Phase == LivePhase.Failed)
            {
                ApplyLiveStatusRow(cells, row, "\u53D6\u4EF7\u5931\u8D25", "#FF8A80");
                return;
            }
            if (cs.Phase == LivePhase.NoData)
            {
                ApplyLiveStatusRow(cells, row, "\u6682\u65E0\u5728\u67B6", "#9AA4B2");
                return;
            }

            bool fallback = cs.Phase == LivePhase.Fallback;
            double[] amounts = new double[] { cs.Min, cs.Avg, cs.Max };
            string color = row == 0
                ? "#E6E6E6"
                : (row == 1 ? MultiCurrencyPlugin.UsdColor.Value : MultiCurrencyPlugin.EurColor.Value);

            for (int metric = 0; metric < ColCount; metric++)
            {
                int dataIndex = row * ColCount + metric;
                CellAmounts[dataIndex] = amounts[metric];
                CellCurrencies[dataIndex] = currency;

                string money;
                if (row == 0)
                {
                    money = FormatMoney(amounts[metric], MultiCurrencyPlugin.Decimals.Value) + " \u20BD";
                }
                else if (row == 1)
                {
                    money = "$" + FormatMoney(amounts[metric], MultiCurrencyPlugin.Decimals.Value);
                }
                else
                {
                    money = "\u20AC" + FormatMoney(amounts[metric], MultiCurrencyPlugin.Decimals.Value);
                }

                // USD/EUR fallback rows carry ONE small prefix, before the first currency sign.
                // The other two numbers (and every live row) stay plain. The RUB line gets NO
                // text at all: long rouble numbers plus a prefix would overflow the cell.
                string text = money;
                if (fallback && metric == 0 && row != 0)
                {
                    text = "\u6C47\u7387 " + money;
                }

                ApplyCell(cells[metric], text, color, dataIndex);
            }
        }


        /// <summary>
        /// General.Enabled toggled off: put the requirement area back to the vanilla look.
        /// The vanilla CG_UpdatePrices already re-enabled its own price panel, so this
        /// only hides our extra cells/header and re-shows the titles our HideRequirementTitle hid.
        /// </summary>
        private static void RestoreVanillaAfterDisable(ItemMarketPricesPanel panel)
        {
            try
            {
                if (panel == null) return;
                AddOfferWindow window = panel.GetComponentInParent<AddOfferWindow>();
                if (window == null) return;

                List<RequirementView> views = GetAllRequirementViews(window);
                for (int i = 0; i < views.Count; i++)
                {
                    RequirementView view = views[i];
                    if (view == null) continue;

                    ClickableUIText[] cells;
                    if (CellsByCurrency.TryGetValue(view._currency, out cells) && cells != null)
                    {
                        for (int j = 0; j < cells.Length; j++)
                        {
                            if (cells[j] != null && cells[j].gameObject.activeSelf)
                                cells[j].gameObject.SetActive(false);
                        }
                    }

                    if (view._inputField != null)
                    {
                        Transform parent = view._inputField.transform.parent;
                        if (parent != null)
                        {
                            Transform header = parent.Find(HeaderName);
                            if (header != null && header.gameObject.activeSelf)
                                header.gameObject.SetActive(false);
                        }
                    }
                }

                RestoreRequirementTitleAfterDisable(panel);
            }
            catch (Exception ex)
            {
                if (MultiCurrencyPlugin.Log != null)
                    MultiCurrencyPlugin.Log.LogError("[RMC][live] restore vanilla UI failed: " + ex);
            }
        }

        private static void RestoreRequirementTitleAfterDisable(ItemMarketPricesPanel panel)
        {
            Transform labels = panel.transform.parent;
            Transform preview = labels != null ? labels.parent : null;
            Transform requirementPart = preview != null ? preview.parent : null;
            if (requirementPart == null) return;

            TextMeshProUGUI[] texts = requirementPart.GetComponentsInChildren<TextMeshProUGUI>(true);
            for (int i = 0; i < texts.Length; i++)
            {
                TextMeshProUGUI text = texts[i];
                if (text == null) continue;

                string value = text.text == null ? string.Empty : text.text.Trim();
                string localizationKey = string.Empty;
                LocalizedText localized = text.GetComponent<LocalizedText>();
                if (localized != null && !string.IsNullOrEmpty(localized.localizationKey))
                    localizationKey = localized.localizationKey;

                bool shouldShow = false;
                for (int k = 0; k < HiddenLocalizationKeys.Length; k++)
                {
                    if (localizationKey == HiddenLocalizationKeys[k]) { shouldShow = true; break; }
                }
                if (!shouldShow && localizationKey.Length == 0 && value.Length > 0)
                {
                    if (value == "\u8981\u6C42" || value.StartsWith("\u8981\u6C42")) shouldShow = true;
                }

                if (shouldShow && !text.gameObject.activeSelf) text.gameObject.SetActive(true);
            }
        }

        private static void ApplyLiveStatusRow(ClickableUIText[] cells, int row, string text, string color)
        {
            ECurrencyType currency = LiveRowOrder[row];
            for (int metric = 0; metric < ColCount; metric++)
            {
                int dataIndex = row * ColCount + metric;
                CellAmounts[dataIndex] = 0;
                CellCurrencies[dataIndex] = currency;
                ApplyCell(cells[metric], text, color, dataIndex);
            }
        }
    }
}
