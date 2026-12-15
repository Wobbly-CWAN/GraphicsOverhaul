// Graphics Overhaul self-test, the walk menu's weather sliders page (weather-design.md 3.2b, "Sliders for testing and
// tuning"): every weather parameter as a bar, live: its value (white), its sweet spot (the blue band), its goal (the yellow
// tick) and a pin (the red tick). Keys while it's open: Up and Down pick a parameter, Left and Right move its pin (Shift: ten
// times as far; the first press pins it where it is), Enter pins or lets go, Delete lets go of every pin, 0 or Backspace go
// back. Pins set a goal, so the value still moves there with its inertia; they're this PC's only.
using System;
using System.Reflection;
using UnityEngine;

namespace GraphicsOverhaulSelfTest
{
    public partial class SelfTest
    {
        private bool _sliders;
        private int _sliderSel;
        private object _sliderState;
        private float[] _sbValue, _sbGoal, _sbLo, _sbHi, _sbPin, _sbMin, _sbMax;
        private string[] _sbNames, _sbUnits;
        private MethodInfo _sbPinShown;
        private FieldInfo _sbOn;
        private PropertyInfo _sbMood, _sbRate;
        private GUIStyle _sbStyle;

        /// <summary>Opens the sliders page over the walk menu; false when the mod's weather state isn't there.</summary>
        private bool OpenSliders()
        {
            _sliderState = ModField("_state");
            if (_sliderState == null) return false;
            var t = _sliderState.GetType();
            float[] F(string n) => t.GetField(n, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)?.GetValue(_sliderState) as float[];
            _sbValue = F("BarValue"); _sbGoal = F("BarGoal"); _sbLo = F("BarLo"); _sbHi = F("BarHi"); _sbPin = F("BarPin");
            _sbMin = F("BarMin"); _sbMax = F("BarMax");
            var sim = t.Assembly.GetType("GraphicsOverhaul.WeatherSim");
            _sbNames = sim?.GetField("Names")?.GetValue(null) as string[];
            _sbUnits = sim?.GetField("Units")?.GetValue(null) as string[];
            _sbPinShown = t.GetMethod("PinShown");
            _sbOn = t.GetField("BarsOn");
            _sbMood = t.GetProperty("Mood");
            _sbRate = t.GetProperty("Rate");
            if (_sbValue == null || _sbNames == null || _sbPinShown == null || _sbOn == null) return false;
            _sbOn.SetValue(_sliderState, true);
            _sliders = true;
            return true;
        }

        private void CloseSliders()
        {
            if (_sliderState != null) _sbOn?.SetValue(_sliderState, false);
            _sliders = false;
        }

        /// <summary>The sliders' keys, every frame while the page is open; false when it closed.</summary>
        private bool SliderKeys()
        {
            if (Input.GetKeyDown(KeyCode.Alpha0) || Input.GetKeyDown(KeyCode.Keypad0) || Input.GetKeyDown(KeyCode.Backspace)) { CloseSliders(); return false; }
            int n = _sbNames.Length;
            if (Input.GetKeyDown(KeyCode.UpArrow)) _sliderSel = (_sliderSel + n - 1) % n;
            if (Input.GetKeyDown(KeyCode.DownArrow)) _sliderSel = (_sliderSel + 1) % n;
            int i = _sliderSel;
            float range = _sbMax[i] - _sbMin[i];
            float step = range * (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ? 0.1f : 0.01f);
            bool pinned = !float.IsNaN(_sbPin[i]);
            float at = pinned ? _sbPin[i] : _sbValue[i];
            if (Input.GetKeyDown(KeyCode.LeftArrow)) Pin(i, pinned ? at - step : at);
            if (Input.GetKeyDown(KeyCode.RightArrow)) Pin(i, pinned ? at + step : at);
            if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) Pin(i, pinned ? (float?)null : _sbValue[i]);
            if (Input.GetKeyDown(KeyCode.Delete)) for (int k = 0; k < n; k++) Pin(k, null);
            return true;
        }

        private void Pin(int i, float? v)
        {
            if (v.HasValue && i != 7) v = Mathf.Clamp(v.Value, _sbMin[i], _sbMax[i]);   // 7: direction wraps
            if (v.HasValue && i == 7) v = Mathf.Repeat(v.Value, 360f);
            _sbPinShown.Invoke(_sliderState, new object[] { i, v });
            Info($"walk sliders: {_sbNames[i]} {(v.HasValue ? $"pinned at {v.Value:0.###}" : "let go")}");
        }

        /// <summary>Drawn from WalkGui while the page is open.</summary>
        private void SlidersGui()
        {
            if (!_sliders || _sliderState == null) return;
            if (_sbStyle == null) _sbStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, normal = { textColor = Color.white } };
            int n = _sbNames.Length;
            const float x0 = 20, y0 = 110, row = 28, nameW = 120, barW = 420, textW = 330;
            float w = nameW + barW + textW + 40, h = 60 + n * row + 40;
            GUI.color = new Color(0, 0, 0, 0.75f);
            GUI.DrawTexture(new Rect(x0, y0, w, h), Texture2D.whiteTexture);
            GUI.color = Color.white;
            string mood = _sbMood?.GetValue(_sliderState) as string;
            GUI.Label(new Rect(x0 + 16, y0 + 8, w, 26), $"Weather sliders: {mood}   (Up/Down pick, Left/Right move the pin, Shift x10, Enter pin/let go, Del all, 0 back)", _sbStyle);
            for (int i = 0; i < n; i++)
            {
                float y = y0 + 44 + i * row;
                bool sel = i == _sliderSel;
                GUI.color = sel ? new Color(1f, 0.9f, 0.3f) : Color.white;
                GUI.Label(new Rect(x0 + 16, y, nameW, row), (sel ? "> " : "  ") + _sbNames[i], _sbStyle);
                GUI.color = Color.white;
                float bx = x0 + 16 + nameW, by = y + 6, bh = row - 12;
                float lo = _sbMin[i], hi = _sbMax[i];
                float X(float v) => bx + barW * Mathf.Clamp01((v - lo) / Mathf.Max(1e-6f, hi - lo));
                Box(new Rect(bx, by, barW, bh), new Color(0.25f, 0.25f, 0.25f, 0.9f));
                Box(new Rect(X(_sbLo[i]), by, Mathf.Max(2f, X(_sbHi[i]) - X(_sbLo[i])), bh), new Color(0.2f, 0.45f, 0.9f, 0.8f));   // the sweet spot
                Box(new Rect(bx, by + bh * 0.3f, Mathf.Max(0f, X(_sbValue[i]) - bx), bh * 0.4f), new Color(0.95f, 0.95f, 0.95f, 0.9f));   // the value
                Box(new Rect(X(_sbGoal[i]) - 1.5f, by - 3, 3, bh + 6), new Color(1f, 0.85f, 0.2f, 1f));   // the goal
                if (!float.IsNaN(_sbPin[i])) Box(new Rect(X(_sbPin[i]) - 2f, by - 5, 4, bh + 10), new Color(1f, 0.25f, 0.2f, 1f));
                string unit = _sbUnits != null && i < _sbUnits.Length && i != 0 ? _sbUnits[i] : "share";
                GUI.Label(new Rect(bx + barW + 12, y, textW, row),
                    $"{_sbValue[i]:0.##} -> {_sbGoal[i]:0.##}  [{_sbLo[i]:0.##}..{_sbHi[i]:0.##}] {unit}{(float.IsNaN(_sbPin[i]) ? "" : $"  pin {_sbPin[i]:0.##}")}", _sbStyle);
            }
            if (_sbRate != null)
                GUI.Label(new Rect(x0 + 16, y0 + 44 + n * row + 6, w, 26), $"rain {(float)_sbRate.GetValue(_sliderState):0.00} mm/h", _sbStyle);
        }

        private static void Box(Rect r, Color c)
        {
            var was = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = was;
        }
    }
}
