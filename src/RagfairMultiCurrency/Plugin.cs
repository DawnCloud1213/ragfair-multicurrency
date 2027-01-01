using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using EFT.UI.Ragfair;
using HarmonyLib;

namespace RagfairMultiCurrency
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class MultiCurrencyPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.dawncloud.ragfairmulticurrency";
        public const string PluginName = "Ragfair Multi Currency Prices";
        public const string PluginVersion = "0.9.0";

        internal static MultiCurrencyPlugin Instance;
        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<string> Scope;
        internal static ConfigEntry<string> PricingMode;
        internal static ConfigEntry<float> UsdRate;
        internal static ConfigEntry<float> EurRate;
        internal static ConfigEntry<bool> ShowUsd;
        internal static ConfigEntry<bool> ShowEur;
        internal static ConfigEntry<int> Decimals;
        internal static ConfigEntry<bool> Colorize;
        internal static ConfigEntry<string> UsdColor;
        internal static ConfigEntry<string> EurColor;
        internal static ConfigEntry<bool> PriceHoverHighlight;
        internal static ConfigEntry<bool> HideVanillaPrices;
        internal static ConfigEntry<float> FontSize;
        internal static ConfigEntry<float> LineSpacing;
        internal static ConfigEntry<bool> CompactQuoteArea;
        internal static ConfigEntry<float> CompactQuoteGap;
        internal static ConfigEntry<bool> DumpLayout;
        internal static ConfigEntry<bool> LogPrices;
        internal static ConfigEntry<bool> InstantAutoSelectSimilar;
        internal static ConfigEntry<bool> MultiKindAutoSelect;
        internal static ConfigEntry<bool> GroupedQuotes;
        internal static ConfigEntry<bool> DryRunGroupedSubmit;

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch. When disabled the price panel behaves exactly like vanilla.");

            Scope = Config.Bind("General", "Scope", "AddOfferWindowOnly",
                new ConfigDescription(
                    "AddOfferWindowOnly = only the 'add offer' window. All = every market price panel in the game.",
                    new AcceptableValueList<string>(new string[] { "AddOfferWindowOnly", "All" })));

            PricingMode = Config.Bind("Pricing", "Mode", "Live",
                new ConfigDescription(
                    "Live = each currency row shows min/avg/max from current same-currency player offers. ConfigOnly = the old fixed-rate conversion of the vanilla mixed-rouble prices only.",
                    new AcceptableValueList<string>(new string[] { "Live", "ConfigOnly" })));

            UsdRate = Config.Bind("Rates", "RoublesPerUsd", 110f,
                new ConfigDescription(
                    "Fallback/ConfigOnly only: how many roubles 1 US dollar is worth. Live rows use the dollar offers themselves.",
                    new AcceptableValueRange<float>(1f, 5000f)));

            EurRate = Config.Bind("Rates", "RoublesPerEur", 130f,
                new ConfigDescription(
                    "Fallback/ConfigOnly only: how many roubles 1 euro is worth. Live rows use the euro offers themselves.",
                    new AcceptableValueRange<float>(1f, 5000f)));

            ShowUsd = Config.Bind("Display", "ShowUsd", true,
                "Append the dollar value to each price line.");

            ShowEur = Config.Bind("Display", "ShowEur", true,
                "Append the euro value to each price line.");

            Decimals = Config.Bind("Display", "Decimals", 0,
                new ConfigDescription(
                    "Decimal places for displayed reference prices (all three rows in Live mode; converted USD/EUR in ConfigOnly mode).",
                    new AcceptableValueRange<int>(0, 2)));

            Colorize = Config.Bind("Display", "Colorize", true,
                "Color the converted values so they stand out from the rouble number.");

            UsdColor = Config.Bind("Display", "UsdColor", "#4CD964",
                "TMP color of the dollar value, used when Colorize is on.");

            EurColor = Config.Bind("Display", "EurColor", "#5B8DEF",
                "TMP color of the euro value, used when Colorize is on.");

            HideVanillaPrices = Config.Bind("Display", "HideVanillaPrices", true,
                "Hide the vanilla rouble price rows in the item preview. Reference prices move into the requirement area instead.");

            PriceHoverHighlight = Config.Bind("Display", "PriceHoverHighlight", true,
                "Reuse the game's built-in button highlight (the same DefaultUIButtonAnimation as the Place Offer button) when hovering a clickable lowest/average/maximum price number.");

            FontSize = Config.Bind("Layout", "FontSize", 14f,
                new ConfigDescription(
                    "Font size of the extra price block. 14 matches the vanilla price rows; raise it if too small for your screen.",
                    new AcceptableValueRange<float>(6f, 60f)));

            LineSpacing = Config.Bind("Layout", "LineSpacing", 1f,
                new ConfigDescription(
                    "Line spacing multiplier of the extra price block.",
                    new AcceptableValueRange<float>(0.5f, 3f)));

            CompactQuoteArea = Config.Bind("Layout", "CompactQuoteArea", true,
                "Tighten the quote area by shrinking only the gaps between its blocks (preview, price table, expiration, overall-trade, fee). The elements themselves keep their size - nothing is scaled or squashed.");

            CompactQuoteGap = Config.Bind("Layout", "CompactQuoteGap", 8f,
                new ConfigDescription(
                    "Vertical gap between the quote-area blocks when CompactQuoteArea is on. The vanilla gap is 20.",
                    new AcceptableValueRange<float>(0f, 20f)));

            DumpLayout = Config.Bind("Debug", "DumpLayout", false,
                "Write the market price panel hierarchy (names, rects, texts) to the BepInEx log once per session. The layout is already captured; turn this on only when the anchor needs re-tuning.");

            LogPrices = Config.Bind("Debug", "LogPrices", true,
                "Write every fetched min/avg/max plus the converted values to the BepInEx log.");

            InstantAutoSelectSimilar = Config.Bind("General", "InstantAutoSelectSimilar", true,
                "Make the 'auto select similar items' checkbox act immediately. Vanilla only stores the flag and applies it the next time the offer window is opened. When unticked, the selection shrinks back to the last clicked item.");

            MultiKindAutoSelect = Config.Bind("General", "MultiKindAutoSelect", true,
                "Let the add-offer window tick several DIFFERENT kinds at once (clicking another kind adds instead of replacing). Ticking 'auto select similar items' then expands every ticked kind using the vanilla filters and the shared cell budget; unticking returns to the items picked by hand. Turn this off to keep the v0.5.0 single-anchor behaviour.");

            GroupedQuotes = Config.Bind("General", "GroupedQuotes", true,
                "When two or more DIFFERENT kinds are selected, show the pending-groups sidebar. Every kind gets its own currency and unit price; submitting sends one independent vanilla offer per kind.");

            DryRunGroupedSubmit = Config.Bind("Debug", "DryRunGroupedSubmit", false,
                "SAFETY TEST ONLY. When true, a grouped submit only logs the planned offers and sends nothing. Leave false for normal play.");


            _harmony = new Harmony(PluginGuid);
            Logger.LogInfo("[RMC] Pricing.Mode=" + PricingMode.Value);

            MethodInfo target = AccessTools.Method(typeof(ItemMarketPricesPanel), "CG_UpdatePrices");
            if (target == null)
            {
                Logger.LogError("[RMC] ItemMarketPricesPanel.CG_UpdatePrices not found. Patch skipped.");
            }
            else
            {
                MethodInfo postfix = typeof(Patches.MarketPricesPanelPatch).GetMethod(
                    "Postfix",
                    BindingFlags.Static | BindingFlags.NonPublic);

                if (postfix == null)
                {
                    Logger.LogError("[RMC] MarketPricesPanelPatch.Postfix not found. Patch skipped.");
                }
                else
                {
                    _harmony.Patch(target, null, new HarmonyMethod(postfix));
                    Logger.LogInfo("[RMC] Patched " + target.DeclaringType.FullName + "." + target.Name);
                }
            }

            MethodInfo updatePrices = AccessTools.Method(typeof(ItemMarketPricesPanel), "UpdatePrices", new Type[] { typeof(string) });
            MethodInfo getMarketPrices = AccessTools.Method(typeof(RagFair), "GetMarketPrices", new Type[] { typeof(string), typeof(Action<ItemMarketPrices>) });
            MethodInfo updatePricesPrefix = typeof(Patches.MarketPricesPanelPatch).GetMethod("UpdatePricesPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo getMarketPricesPrefix = typeof(Patches.MarketPricesPanelPatch).GetMethod("GetMarketPricesPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            if (updatePrices == null || getMarketPrices == null || updatePricesPrefix == null || getMarketPricesPrefix == null)
            {
                Logger.LogError("[RMC] price template guard targets not found. Stale price guard disabled.");
            }
            else
            {
                _harmony.Patch(updatePrices, new HarmonyMethod(updatePricesPrefix));
                _harmony.Patch(getMarketPrices, new HarmonyMethod(getMarketPricesPrefix));
                Logger.LogInfo("[RMC] Patched price template guard (UpdatePrices prefix + GetMarketPrices wrapper)");
            }

            PatchAddOfferResultLog();
            PatchAutoSelectSimilar();
            PatchGroupedQuotes();
        }

        private void PatchGroupedQuotes()
        {
            // AccessTools.Method(..., "Show") resolves the inherited parameterless base Window<TContext>.Show(),
            // not the 7-arg AddOfferWindow.Show overload the offer flow actually calls. Pick the declared one.
            MethodInfo show = null;
            foreach (MethodInfo candidate in typeof(AddOfferWindow).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (candidate.Name == "Show" && candidate.GetParameters().Length == 7) { show = candidate; break; }
            }
            MethodInfo update = AccessTools.Method(typeof(AddOfferWindow), "Update");
            MethodInfo close = AccessTools.Method(typeof(AddOfferWindow), "Close");
            MethodInfo addOffer = AccessTools.Method(typeof(AddOfferWindow), "AddOffer");
            MethodInfo showPrefix = typeof(Patches.GroupedQuotesPatch).GetMethod("ShowPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo showPostfix = typeof(Patches.GroupedQuotesPatch).GetMethod("ShowPostfix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo updatePostfix = typeof(Patches.GroupedQuotesPatch).GetMethod("UpdatePostfix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo closePrefix = typeof(Patches.GroupedQuotesPatch).GetMethod("ClosePrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo addPrefix = typeof(Patches.GroupedQuotesPatch).GetMethod("AddOfferPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo killView = AccessTools.Method(typeof(EFT.UI.DragAndDrop.RagfairNewOfferItemView), "Kill");
            MethodInfo deselectItem = AccessTools.Method(typeof(EFT.UI.RagfairNewOfferContext), "DeselectItem");
            MethodInfo killPrefix = typeof(Patches.GroupedQuotesPatch).GetMethod("OfferItemViewKillPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo killPostfix = typeof(Patches.GroupedQuotesPatch).GetMethod("OfferItemViewKillPostfix", BindingFlags.Static | BindingFlags.NonPublic);
            MethodInfo deselectPrefix = typeof(Patches.GroupedQuotesPatch).GetMethod("DeselectItemPrefix", BindingFlags.Static | BindingFlags.NonPublic);
            if (show == null || update == null || close == null || addOffer == null || showPrefix == null || showPostfix == null || updatePostfix == null || closePrefix == null || addPrefix == null || killView == null || deselectItem == null || killPrefix == null || killPostfix == null || deselectPrefix == null)
            {
                Logger.LogError("[RMC] GroupedQuotesPatch hooks not found. Grouped quotes feature skipped.");
                return;
            }
            _harmony.Patch(show, new HarmonyMethod(showPrefix), new HarmonyMethod(showPostfix));
            _harmony.Patch(update, null, new HarmonyMethod(updatePostfix));
            _harmony.Patch(close, new HarmonyMethod(closePrefix));
            _harmony.Patch(addOffer, new HarmonyMethod(addPrefix));
            _harmony.Patch(killView, new HarmonyMethod(killPrefix), new HarmonyMethod(killPostfix));
            _harmony.Patch(deselectItem, new HarmonyMethod(deselectPrefix));
            Logger.LogInfo("[RMC] Grouped quotes patch installed");
        }

        /// <summary>
        /// The "auto select similar items" patches. Since v0.6.0 SelectItem also gets a prefix
        /// that runs the multi-kind variant: ticking several different kinds accumulates, then
        /// the toggle expands every ticked kind into its similar items. With
        /// General.MultiKindAutoSelect off the prefix falls through to vanilla and the postfix
        /// keeps the v0.5.0 single-anchor behaviour.
        /// </summary>
        private static void AddOfferResultPrefix(object __0)
        {
            try
            {
                if (__0 == null) { MultiCurrencyPlugin.Log.LogInfo("[RMC] ragfair addOffer result: <null>"); return; }
                Type t = __0.GetType();
                PropertyInfo succeedProp = t.GetProperty("Succeed");
                PropertyInfo errorProp = t.GetProperty("Error");
                object success = succeedProp != null ? succeedProp.GetValue(__0, null) : null;
                object err = errorProp != null ? errorProp.GetValue(__0, null) : null;
                MultiCurrencyPlugin.Log.LogInfo("[RMC] ragfair addOffer result: succeed=" + success + " error=" + (err ?? "<null>"));
            }
            catch (Exception ex) { MultiCurrencyPlugin.Log.LogError("[RMC] addOffer result log failed: " + ex); }
        }

        private void PatchAddOfferResultLog()
        {
            try
            {
                Type cg = typeof(RagFair).GetNestedType("CG_AddOffer", BindingFlags.NonPublic | BindingFlags.Public);
                MethodInfo target = null;
                if (cg != null)
                {
                    foreach (MethodInfo m in cg.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.Name == "method_0" && m.GetParameters().Length == 1) { target = m; break; }
                    }
                }
                MethodInfo prefix = typeof(MultiCurrencyPlugin).GetMethod("AddOfferResultPrefix", BindingFlags.Static | BindingFlags.NonPublic);
                if (target == null || prefix == null)
                {
                    Logger.LogError("[RMC] ragfair addOffer result logger target not found. Submit result will be unlogged.");
                    return;
                }
                _harmony.Patch(target, new HarmonyMethod(prefix));
                Logger.LogInfo("[RMC] Patched RagFair/CG_AddOffer.method_0 result logger");
            }
            catch (Exception ex) { Logger.LogError("[RMC] patch addOffer result logger failed: " + ex); }
        }

        private void PatchAutoSelectSimilar()
        {
            MethodInfo toggle = AccessTools.Method(typeof(EFT.UI.Ragfair.AddOfferWindow), "AutoSelectSimilarChanged");
            MethodInfo selectItem = AccessTools.Method(typeof(EFT.UI.RagfairNewOfferContext), "SelectItem", new Type[] { typeof(EFT.InventoryLogic.Item) });

            MethodInfo togglePostfix = typeof(Patches.AutoSelectSimilarPatch).GetMethod(
                "TogglePostfix",
                BindingFlags.Static | BindingFlags.NonPublic);

            MethodInfo selectPrefix = typeof(Patches.AutoSelectSimilarPatch).GetMethod(
                "SelectItemPrefix",
                BindingFlags.Static | BindingFlags.NonPublic);

            MethodInfo selectPostfix = typeof(Patches.AutoSelectSimilarPatch).GetMethod(
                "SelectItemPostfix",
                BindingFlags.Static | BindingFlags.NonPublic);

            if (toggle == null || selectItem == null || togglePostfix == null || selectPrefix == null || selectPostfix == null)
            {
                Logger.LogError("[RMC] auto select similar targets not found. That feature is disabled.");
                return;
            }

            _harmony.Patch(toggle, null, new HarmonyMethod(togglePostfix));
            _harmony.Patch(selectItem, new HarmonyMethod(selectPrefix), new HarmonyMethod(selectPostfix));

            Logger.LogInfo("[RMC] Patched AddOfferWindow.AutoSelectSimilarChanged and RagfairNewOfferContext.SelectItem (prefix + postfix)");
        }

        private void OnDestroy()
        {
            if (_harmony != null)
            {
                _harmony.UnpatchSelf();
                _harmony = null;
            }
        }
    }
}