using System;
using System.Collections.Generic;
using System.Reflection;
using EFT.UI;
using EFT.UI.Ragfair;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace RagfairMultiCurrency.Patches
{
    /// <summary>
    /// Gives the clickable price cells the same hover feedback as the vanilla Place Offer button.
    /// The visual is driven by the REAL EFT.UI.DefaultUIButtonAnimation kept on the submit button:
    /// highlighted colour, white fading Background image and the little -15px slide all come from it.
    /// </summary>
    internal static class PriceHoverEffect
    {
        private const string BackgroundSuffix = "_HoverBackground";
        internal static readonly Color DefaultTextColor = new Color(0.89f, 0.945f, 0.973f, 1f);

        private static readonly FieldInfo PointerEnterField = typeof(TweenAnimatedButton).GetField("_pointerEnter", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>
        /// Keeps the Label normal colour in sync with the colour the price cell wants. If the pointer is
        /// currently inside the cell, only the colour to restore on PointerExit is changed (the animation
        /// is intentionally showing the native highlighted, dark label colour right now).
        /// </summary>
        internal static void SetNormalColor(ClickableUIText cell, Color color)
        {
            if (cell == null || cell._textMessage == null) return;
            TweenAnimatedButton tween = cell.GetComponent<TweenAnimatedButton>();
            if (tween == null) { cell._textMessage.color = color; return; }
            DefaultUIButtonAnimation anim = tween._animation as DefaultUIButtonAnimation;
            if (anim != null) anim._normalLabelColor = color;
            bool hovered = PointerEnterField != null && PointerEnterField.GetValue(tween) is bool && (bool)PointerEnterField.GetValue(tween);
            if (!hovered) cell._textMessage.color = color;
        }

        private static T GetField<T>(object instance, string name) where T : class
        {
            if (instance == null) return null;
            FieldInfo field = instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field == null ? null : field.GetValue(instance) as T;
        }

        private static void Detach(ClickableUIText cell)
        {
            TweenAnimatedButton tween = cell.GetComponent<TweenAnimatedButton>();
            if (tween == null) return;
            DefaultUIButtonAnimation anim = tween._animation as DefaultUIButtonAnimation;
            GameObject bg = null;
            if (anim != null && anim.Background != null) bg = anim.Background.gameObject;
            UnityEngine.Object.Destroy(tween);
            if (anim != null) UnityEngine.Object.Destroy(anim);
            if (bg != null) UnityEngine.Object.Destroy(bg);
        }

        private static void CopyColor(DefaultUIButtonAnimation from, DefaultUIButtonAnimation to, string fieldName)
        {
            FieldInfo field = typeof(DefaultUIButtonAnimation).GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null) field.SetValue(to, field.GetValue(from));
        }

        /// <summary>Idempotent. Safe to call on every price refresh; exits fast once the cell is wired.</summary>
        internal static void Ensure(ClickableUIText cell, AddOfferWindow window)
        {
            try
            {
                if (cell == null || window == null) return;
                if (!MultiCurrencyPlugin.Enabled.Value || !MultiCurrencyPlugin.PriceHoverHighlight.Value) { Detach(cell); return; }
                if (cell.GetComponent<TweenAnimatedButton>() != null) return;
                if (cell._textMessage == null) return;

                DefaultUIButton button = GetField<DefaultUIButton>(window, "_addOfferButton");
                if (button == null || button._button == null) return;
                DefaultUIButtonAnimation source = button._button._animation as DefaultUIButtonAnimation;
                if (source == null || source.Background == null || source.Image == null || source.Label == null) return;

                RectTransform cellRect = cell.transform as RectTransform;
                Transform parent = cell.transform.parent;
                if (cellRect == null || parent == null) return;

                string bgName = cell.name + BackgroundSuffix;
                Transform existing = parent.Find(bgName);
                Image bgImage;
                RectTransform bgRect;
                if (existing != null)
                {
                    bgRect = existing as RectTransform;
                    bgImage = existing.GetComponent<Image>();
                }
                else
                {
                    // Clone the vanilla button Background so sprite / material / tint match the native highlight.
                    GameObject bgGo = UnityEngine.Object.Instantiate(source.Background.gameObject, parent, false);
                    bgGo.name = bgName;
                    bgRect = bgGo.GetComponent<RectTransform>();
                    bgImage = bgGo.GetComponent<Image>();
                    if (bgRect == null || bgImage == null) { UnityEngine.Object.Destroy(bgGo); return; }

                    // Put the Image immediately behind its text cell (uGUI draw order = sibling order).
                    int cellIndex = cellRect.GetSiblingIndex();
                    bgRect.SetSiblingIndex(cellIndex);
                    bgRect.anchorMin = cellRect.anchorMin;
                    bgRect.anchorMax = cellRect.anchorMax;
                    bgRect.pivot = cellRect.pivot;
                    bgRect.offsetMin = cellRect.offsetMin;
                    bgRect.offsetMax = cellRect.offsetMax;
                    bgRect.localRotation = Quaternion.identity;
                    bgRect.localScale = Vector3.one;
                }
                bgImage.raycastTarget = false;

                GameObject go = cell.gameObject;
                bool wasActive = go.activeSelf;
                go.SetActive(false);
                TweenAnimatedButton tween = go.AddComponent<TweenAnimatedButton>();
                DefaultUIButtonAnimation anim = go.AddComponent<DefaultUIButtonAnimation>();

                anim.Background = bgRect;
                anim.Image = bgImage;
                anim.Label = cell._textMessage;
                anim.Icon = null;
                anim._stateAttachments = new Dictionary<EButtonAnimationState, GameObject>();
                anim._changeColors = source._changeColors;
                anim._normalLabelColor = cell._textMessage.color;
                anim._highlightedLabelColor = source._highlightedLabelColor;
                anim._backgorundNormalStateAplha = source._backgorundNormalStateAplha;
                CopyColor(source, anim, "_normalImageColor");
                CopyColor(source, anim, "_highlightedImageColor");
                CopyColor(source, anim, "_normalIconColor");
                CopyColor(source, anim, "_highlightedIconColor");

                tween._animation = anim;
                tween._interactable = true;
                go.SetActive(wasActive);

                // Establish the normal state explicitly (Image is transparent, text keeps its price colour).
                anim.SetState(EButtonAnimationState.Normal);
                if (MultiCurrencyPlugin.LogPrices.Value) MultiCurrencyPlugin.Log.LogInfo("[RMC] hover highlight attached to " + cell.name);
            }
            catch (Exception ex)
            {
                if (MultiCurrencyPlugin.Log != null) MultiCurrencyPlugin.Log.LogError("[RMC] hover highlight setup failed: " + ex);
            }
        }
    }
}