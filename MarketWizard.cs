using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ExileCore;
using ExileCore.PoEMemory.Elements.Village;
using ExileCore.PoEMemory.MemoryObjects;
using ExileCore.PoEMemory.Models;
using ExileCore.Shared.Helpers;
using Hexa.NET.ImGui;
using ImGuiNET;
using MoreLinq;
using SharpDX;
using Vector2 = System.Numerics.Vector2;

namespace MarketWizard;

public class MarketWizard : BaseSettingsPlugin<MarketWizardSettings>
{
    private Func<BaseItemType, double> _getNinjaValue;
    private int _spread = 1;

    // Fake overlay panel state
    private int _wantQty = 1;
    private int _haveQty = 35;
    private double _suggestedRate;
    private double _bestCompetingRate;
    private string _lastItemKey = "";
    private string _applyStatus = "";
    private bool _isApplying;

    private static readonly Random _rng = new Random();

    public override bool Initialise()
    {
        return true;
    }

    public override void AreaChange(AreaInstance area)
    {
    }

    public override Job Tick()
    {
        _getNinjaValue = GameController.PluginBridge.GetMethod<Func<BaseItemType, double>>("NinjaPrice.GetBaseItemTypeValue");
        return null;
    }

    private double? GetNinjaRatio(BaseItemType wantedItem, BaseItemType offeredItem)
    {
        return _getNinjaValue?.Invoke(wantedItem) / _getNinjaValue?.Invoke(offeredItem);
    }

    public override void Render()
    {
        if (GameController.IngameState.IngameUi.CurrencyExchangePanel is not { IsVisible: true } panel)
        {
            return;
        }

        if (panel is not { WantedItemType: { } wantedItemType, OfferedItemType: { } offeredItemType })
        {
            return;
        }

        var realWant = ParseInt(panel.WantedItemCountInput?.Text);
        var realHave = ParseInt(panel.OfferedItemCountInput?.Text);

        // Re-initialize the fake offer when the currency pair changes.
        var itemKey = $"{wantedItemType.Metadata}|{offeredItemType.Metadata}";
        if (itemKey != _lastItemKey)
        {
            _lastItemKey = itemKey;

            // Chaos Orb pairs auto-choose the suggestion direction: having chaos
            // asks above it, wanting chaos undercuts the competition.
            if (IsChaosOrb(offeredItemType))
            {
                Settings.SuggestAbove.Value = true;
            }
            else if (IsChaosOrb(wantedItemType))
            {
                Settings.SuggestAbove.Value = false;
            }

            RefreshSuggestion(panel);
            _applyStatus = "";
        }

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new Vector2(viewport.Pos.X + viewport.Size.X * 0.34f, viewport.Pos.Y + 110f), ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(new Vector2(460, 640), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("MarketWizard##mwPanel"))
        {
            ImGui.End();
            return;
        }

        DrawTradeOfferPanel(wantedItemType, offeredItemType, realWant, realHave);

        ImGui.Separator();

        if (ImGui.TreeNode("Stock Window##mwStockWindow"))
        {
            var offeredStock = panel.OfferedItemStock.Select(x => (x.Give, x.Get, Ratio: x.Get / (float)x.Give, ListedCount: x.ListedCount * x.Give / (float)x.Get))
                .Where(x => x.Get != 0 && x.Give != 0 && x.ListedCount > 0).ToList();
            var wantedStock = panel.WantedItemStock.Select(x => (x.Give, x.Get, Ratio: x.Give / (float)x.Get, x.ListedCount))
                .Where(x => x.Get != 0 && x.Give != 0 && x.ListedCount > 0).ToList();
            var leftPoints = offeredStock
                .OrderByDescending(x => x.Ratio)
                .Aggregate((0f, new List<(float Ratio, float ListedCount)>().AsEnumerable()), (a, x) =>
                    (x.ListedCount + a.Item1, a.Item2.Append((x.Ratio, x.ListedCount + a.Item1))))
                .Item2.Reverse().ToList();
            var rightPoints = wantedStock
                .OrderBy(x => x.Ratio)
                .Aggregate((0, new List<(float Ratio, float ListedCount)>().AsEnumerable()), (a, x) =>
                    (x.ListedCount + a.Item1, a.Item2.Append((x.Ratio, x.ListedCount + a.Item1))))
                .Item2.ToList();
            var wantedItemStockRest = panel.WantedItemStock.FirstOrDefault(x => x.Give == 0 && x.Get == 0);
            var offeredItemStockRest = panel.OfferedItemStock.FirstOrDefault(x => x.Give == 0 && x.Get == 0);
            if (leftPoints.Any() || rightPoints.Any())
            {
                var trueLeftmostX = leftPoints.Concat(rightPoints).First().Ratio;
                var trueRightmostX = leftPoints.Concat(rightPoints).Last().Ratio;
                var expansionCoefficient = 0.05f;
                var expansionAmount = (trueRightmostX - trueLeftmostX) * expansionCoefficient;
                if (rightPoints.Any() && wantedItemStockRest is { ListedCount: > 0 and var restRightListed })
                {
                    rightPoints.Add((trueRightmostX + expansionAmount, restRightListed + rightPoints.Last().ListedCount));
                }

                if (leftPoints.Any() && offeredItemStockRest is { ListedCount: > 0 and var restLeftListed })
                {
                    leftPoints.Insert(0, (trueLeftmostX - expansionAmount, restLeftListed / leftPoints.First().Ratio + leftPoints.First().ListedCount));
                }

                var (leftmostX, rightmostX) = (trueLeftmostX - expansionAmount * 2, trueRightmostX + expansionAmount * 2);

                var graphSizeX = ImGui.GetContentRegionAvail().X - Settings.GraphPadding.Value * 2;
                var graphSizeY = Settings.GraphHeight.Value;

                float RatioToU(double ratio) => (float)((ratio - leftmostX) / (rightmostX - leftmostX));
                Vector2 UvToXy(Vector2 v) => v * new Vector2(graphSizeX, -graphSizeY) + new Vector2(0, graphSizeY);
                Vector2 UvToXyBottom(Vector2 v) => v * new Vector2(graphSizeX, 0) + new Vector2(0, graphSizeY);

                var topY = Math.Max(leftPoints.FirstOrDefault().ListedCount, rightPoints.LastOrDefault().ListedCount);
                var logTopY = topY > 1.0f ? MathF.Log(topY) : 1.0f; // avoid div-by-zero when topY == 1
                var leftPointsUv = leftPoints.Select(x => new Vector2(RatioToU(x.Ratio), MathF.Log(x.ListedCount + 1) / logTopY))
                    .Prepend(new Vector2(0, 0))
                    .ToList();
                var rightPointsUv = rightPoints.Select(x => new Vector2(RatioToU(x.Ratio), MathF.Log(x.ListedCount + 1) / logTopY))
                    .Append(new Vector2(1, 0))
                    .ToList();

                var leftPointXyPairs = leftPointsUv.Pairwise((l, r) => new[]
                {
                    UvToXy(r with { X = l.X }),
                    UvToXy(r)
                }).ToList();
                var cursorScreenPos = ImGui.GetCursorScreenPos() + new Vector2(Settings.GraphPadding.Value, 0);

                Vector2[] leftPointsXy = leftPointXyPairs.SelectMany(x => x)
                    .Concat(leftPointsUv.AsEnumerable().Reverse().Select(UvToXyBottom))
                    .Select(x => x + cursorScreenPos)
                    .ToArray();
                var rightPointXyPairs = rightPointsUv.Pairwise((l, r) => new[]
                {
                    UvToXy(l),
                    UvToXy(l with { X = r.X })
                }).ToList();
                Vector2[] rightPointsXy = rightPointXyPairs.SelectMany(x => x)
                    .Concat(rightPointsUv.AsEnumerable().Reverse().Select(UvToXyBottom))
                    .Select(x => x + cursorScreenPos)
                    .ToArray();

                var drawList = ImGui.GetWindowDrawList();
                foreach (var pair in leftPointXyPairs)
                {
                    drawList.AddRectFilled(pair[0] + cursorScreenPos, pair[1] with { Y = graphSizeY } + cursorScreenPos,
                        (Color.Red with { A = 60 }).ToImgui());
                }

                foreach (var pair in rightPointXyPairs)
                {
                    drawList.AddRectFilled(pair[0] + cursorScreenPos, pair[1] with { Y = graphSizeY } + cursorScreenPos,
                        (Color.Green with { A = 60 }).ToImgui());
                }

                unsafe
                {
                    fixed (Vector2* lp = leftPointsXy, rp = rightPointsXy)
                    {
                        drawList.AddPolyline(lp, leftPointsXy.Length, Color.Red.ToImgui(), 1f, ImDrawFlags.Closed);
                        drawList.AddPolyline(rp, rightPointsXy.Length, Color.Green.ToImgui(), 1f, ImDrawFlags.Closed);
                    }
                }


                var lineDict = new Dictionary<int, float>();
                var numberSet = new HashSet<string>();

                float GetLineHeight(int key)
                {
                    if (lineDict.TryGetValue(key, out var height))
                    {
                        return height;
                    }

                    height = lineDict.Count * ImGui.GetTextLineHeight() + cursorScreenPos.Y + graphSizeY +
                             (ImGui.GetTextLineHeightWithSpacing() - ImGui.GetTextLineHeight()) / 2;
                    lineDict[key] = height;
                    return height;
                }

                var leftString = ((double)trueLeftmostX).FormatNumber(2, 0.2);
                if (numberSet.Add(leftString))
                {
                    DrawTextMiddle(drawList, leftString, new Vector2(cursorScreenPos.X, GetLineHeight(0)));
                }

                var rightString = ((double)trueRightmostX).FormatNumber(2, 0.2);
                if (numberSet.Add(rightString))
                {
                    DrawTextMiddle(drawList, rightString, new Vector2(cursorScreenPos.X + graphSizeX, GetLineHeight(0)));
                }

                if (leftPoints.Any())
                {
                    double ratio = leftPoints.Last().Ratio;
                    var leftMString = ratio.FormatNumber(2, 0.2);
                    if (numberSet.Add(leftMString))
                    {
                        DrawTextMiddle(drawList, leftMString, new Vector2(cursorScreenPos.X + UvToXy(new Vector2(RatioToU(ratio), 0)).X, GetLineHeight(1)));
                    }
                }

                if (rightPoints.Any())
                {
                    double ratio = rightPoints.First().Ratio;
                    var rightMString = ratio.FormatNumber(2, 0.2);
                    if (numberSet.Add(rightMString))
                    {
                        DrawTextMiddle(drawList, rightMString, new Vector2(cursorScreenPos.X + UvToXy(new Vector2(RatioToU(ratio), 0)).X, GetLineHeight(1)));
                    }
                }

                if (GetNinjaRatio(wantedItemType, offeredItemType) is { } ninjaRatio)
                {
                    var ninjaU = RatioToU((float)ninjaRatio);
                    if (ninjaU >= 0 && ninjaU <= 1)
                    {
                        var ninjaUvLow = new Vector2(ninjaU, 0);
                        var ninjaUvHigh = new Vector2(ninjaU, 0.3f);
                        drawList.AddLine(UvToXy(ninjaUvLow) + cursorScreenPos, UvToXy(ninjaUvHigh) + cursorScreenPos, Color.White.ToImgui(), 3);
                        var ninjaString = ninjaRatio.FormatNumber(2, 0.2);
                        if (numberSet.Add(ninjaString))
                        {
                            DrawTextMiddle(drawList, ninjaString, new Vector2(cursorScreenPos.X + UvToXy(ninjaUvLow).X, GetLineHeight(2)));
                        }
                    }
                }

                ImGui.Dummy(new Vector2(graphSizeX + Settings.GraphPadding.Value * 2,
                    graphSizeY + ImGui.GetTextLineHeightWithSpacing() + (lineDict.Count - 1) * ImGui.GetTextLineHeight()));
            }

            if (ImGui.BeginTable("orderbook", 2))
            {
                ImGui.TableSetupColumn("Offered item listings");
                ImGui.TableSetupColumn("Wanted item listings");
                ImGui.TableHeadersRow();
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.BeginTable("offeredStock", 2))
                {
                    ImGui.TableSetupColumn("Ratio");
                    ImGui.TableSetupColumn("Count (in wanted items)");
                    ImGui.TableHeadersRow();
                    foreach (var offeredStockItem in offeredStock)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.Text($"1:{(offeredStockItem.Ratio >= 1 ? offeredStockItem.Ratio : 1.0 / offeredStockItem.Ratio):F2}");
                        ImGui.TableNextColumn();
                        ImGui.Text($"{offeredStockItem.ListedCount}");
                    }

                    if (offeredItemStockRest is { ListedCount: > 0 })
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.Text($"<{((double)offeredStock.Last().Ratio).FormatNumber(2, 0.2)}");
                        ImGui.TableNextColumn();
                        ImGui.Text($"{offeredItemStockRest.ListedCount / offeredStock.Last().Ratio:F1}");
                    }

                    ImGui.EndTable();
                }

                ImGui.TableNextColumn();

                if (ImGui.BeginTable("wantedStock", 2))
                {
                    ImGui.TableSetupColumn("Ratio");
                    ImGui.TableSetupColumn("Count");
                    ImGui.TableHeadersRow();
                    foreach (var wantedStockItem in wantedStock)
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.Text($"1:{(wantedStockItem.Ratio >= 1 ? wantedStockItem.Ratio : 1.0 / wantedStockItem.Ratio):F2}");
                        ImGui.TableNextColumn();
                        ImGui.Text($"{wantedStockItem.ListedCount}");
                    }

                    if (wantedItemStockRest is { ListedCount: > 0 })
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.Text($">{((double)wantedStock.Last().Ratio).FormatNumber(2, 0.2)}");
                        ImGui.TableNextColumn();
                        ImGui.Text($"{wantedItemStockRest.ListedCount}");
                    }

                    ImGui.EndTable();
                }

                ImGui.EndTable();
            }

            ImGui.Text($"Total {wantedItemType.BaseName} volume: {panel.WantedItemStock.Sum(x => x.ListedCount)}");
            ImGui.Text($"Total {offeredItemType.BaseName} volume: {panel.OfferedItemStock.Sum(x => x.ListedCount)}");
            ImGui.SliderInt("Spread depth", ref _spread, 1, Settings.MaxSpreadDepth);
            ImGui.Text($"Spread: {((wantedStock.SkipWhile((w, i) => wantedStock.Take(i + 1).Sum(ww => ww.ListedCount) < _spread).FirstOrDefault().Ratio /
                offeredStock.SkipWhile((o, i) => offeredStock.Take(i + 1).Sum(oo => oo.ListedCount) < _spread).FirstOrDefault().Ratio - 1) * 100) switch {
                    < 0 => "Unknown",
                    float.NaN => "Unknown",
                    var x => x.ToString("F0") + "%%"
                }}");
            ImGui.TreePop();
        }

        ImGui.End();
    }

    private void RefreshSuggestion(CurrencyExchangePanel panel)
    {
        var bestRate = ComputeSuggestedRate(panel);
        _bestCompetingRate = bestRate;

        ComputeSuggestion(bestRate, Settings.PriceOffset.Value, 2.0, Settings.SuggestAbove.Value); // normal: nearest 0.5 below (or above if toggled)

        if (_wantQty < 1) _wantQty = 1;
        if (_haveQty < 1) _haveQty = 1;
        _suggestedRate = (double)_haveQty / _wantQty;
    }

    // Compute the suggested offer. precision is the display-space step
    // (2.0 = nearest 0.5, 10.0 = nearest 0.1). above flips the direction so the
    // suggestion lands ABOVE the best competing price instead of undercutting it.
    private void ComputeSuggestion(double bestRate, int offset, double precision, bool above)
    {
        // "-1 method" (whole-number undercut) only when undercutting (below).
        if (!above && bestRate < 1.0 && 1.0 / bestRate >= 6.0)
        {
            var wantQty = Math.Max(1, (int)Math.Round(1.0 / bestRate - 1.0));
            _haveQty = 1;
            _wantQty = wantQty;
            _suggestedRate = 1.0 / wantQty;
            return;
        }

        // Big ratios: direction-aware (above = floor+offset, below = ceil-offset).
        if (bestRate >= 5.0)
        {
            var wantQty = Math.Max(1, Settings.DefaultWantQty.Value);
            if (above)
                _haveQty = Math.Max(1, (int)Math.Floor(bestRate * wantQty) + offset);
            else
                _haveQty = Math.Max(1, (int)Math.Ceiling(bestRate * wantQty) - offset);
            _wantQty = wantQty;
            _suggestedRate = (double)_haveQty / _wantQty;
            return;
        }

        ApplyCoprimeSuggestion(bestRate, offset, precision, above);
    }

    // Suggest a price relative to the best competing price in displayed "1:X" space
    // (always >= 1). Rounds to the nearest precision step away from best:
    // below (default) floors under best, above (toggled) ceils over best.
    // Works in display space so the < 1 inversion doesn't flip the direction.
    private void ApplyCoprimeSuggestion(double bestRate, int offset, double precision, bool above)
    {
        // Best competing rate expressed in the displayed "1:X" form.
        var bestDisplay = bestRate >= 1 ? bestRate : 1.0 / bestRate;

        double targetDisplay;
        if (above)
        {
            // Ceil to a precision step over best.
            targetDisplay = Math.Ceiling(bestDisplay * precision) / precision;
            if (targetDisplay <= bestDisplay) targetDisplay += 1.0 / precision; // strictly above best
            if (targetDisplay <= 0) targetDisplay = bestDisplay + 1.0 / precision;
        }
        else
        {
            // Floor to a precision step under best.
            targetDisplay = Math.Floor(bestDisplay * precision) / precision;
            if (targetDisplay >= bestDisplay) targetDisplay -= 1.0 / precision; // strictly below best
            if (targetDisplay <= 0) targetDisplay = Math.Max(1.0 / precision, bestDisplay - offset);
        }

        var baseDen = Math.Max(1, (int)precision);
        int have, want;
        if (bestRate >= 1)
        {
            // rate >= 1: have/want == targetDisplay
            want = baseDen;
            have = Math.Max(1, (int)Math.Round(targetDisplay * want));
        }
        else
        {
            // rate < 1: want/have == targetDisplay  =>  have/want == 1/targetDisplay
            have = baseDen;
            want = Math.Max(1, (int)Math.Round(targetDisplay * have));
        }

        // Guarantee the correct strict direction vs best competing in display space.
        while (true)
        {
            var d = have / (double)want;
            var shown = d >= 1 ? d : 1.0 / d;
            var ok = above ? shown > bestDisplay : shown < bestDisplay;
            if (ok || (have <= 1 && want <= 1)) break;
            if (bestRate >= 1)
            {
                if (above) have = Math.Max(1, have + 1); else have = Math.Max(1, have - 1);
            }
            else
            {
                if (above) want = Math.Max(1, want + 1); else want = Math.Max(1, want - 1);
            }
            if (have <= 1 && want <= 1) break;
        }

        var g = Gcd(have, want);
        if (g > 1) { have /= g; want /= g; }

        _suggestedRate = (double)have / want;
        _wantQty = want;
        _haveQty = have;
    }

    // Competing maker orders on the offered side: "Give X offered for 1 wanted".
    // Best competing offer = max offered-per-wanted (after volume filtering).
    // Suggested = precision-step away from best (below by default, above if
    // SuggestAbove is toggled) (see ComputeSuggestion/ApplyCoprimeSuggestion).
    // Ignores listings whose ListedCount is below MinListedCountPct% of the max count
    // (filters lone whale/small-count outliers before picking best competing price).
    private double ComputeSuggestedRate(CurrencyExchangePanel panel)
    {
        var listings = panel.OfferedItemStock
            .Where(x => x.Give > 0 && x.Get > 0)
            .Select(x => (Rate: (double)x.Get / x.Give, Count: x.ListedCount))
            .Where(x => x.Count > 0)
            .ToList();
        if (!listings.Any())
        {
            return 1;
        }

        var maxCount = listings.Max(x => x.Count);
        var threshold = maxCount * Settings.MinListedCountPct.Value / 100.0;
        var filtered = listings.Where(x => x.Count >= threshold).ToList();
        if (!filtered.Any())
        {
            return 1;
        }

        return filtered.Max(x => x.Rate);
    }

    // Chaos Orb is identified by its exact base name (the same value the UI
    // prints after "Have:"/"Want:").
    private static bool IsChaosOrb(BaseItemType item)
    {
        return item is not null
            && string.Equals(item.BaseName, "Chaos Orb", StringComparison.OrdinalIgnoreCase);
    }

    private static int Gcd(int a, int b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            var t = a % b;
            a = b;
            b = t;
        }
        return a == 0 ? 1 : a;
    }

    private void DrawTradeOfferPanel(BaseItemType wanted, BaseItemType offered, int realWant, int realHave)
    {
        ImGui.Text($"Have: {offered.BaseName}");
        ImGui.InputInt("##mwHaveQty", ref _haveQty, 0);
        if (_haveQty < 1) _haveQty = 1;
        ImGui.SameLine();
        if (ImGui.SmallButton("+##mwHavePlus")) { _haveQty *= 2; _wantQty *= 2; }
        ImGui.SameLine();
        if (ImGui.SmallButton("-##mwHaveMinus")) { _haveQty = Math.Max(1, _haveQty / 2); _wantQty = Math.Max(1, _wantQty / 2); }

        ImGui.Text($"Want: {wanted.BaseName}");
        ImGui.InputInt("##mwWantQty", ref _wantQty, 0);
        if (_wantQty < 1) _wantQty = 1;
        ImGui.SameLine();
        if (ImGui.SmallButton("+##mwWantPlus")) { _haveQty *= 2; _wantQty *= 2; }
        ImGui.SameLine();
        if (ImGui.SmallButton("-##mwWantMinus")) { _haveQty = Math.Max(1, _haveQty / 2); _wantQty = Math.Max(1, _wantQty / 2); }

        var rate = _wantQty > 0 ? _haveQty / (double)_wantQty : 0;
        ImGui.Text($"Ratio: 1:{(rate >= 1 ? rate : 1.0 / rate):F4} {offered.BaseName} per {wanted.BaseName}");
        ImGui.Text($"Best competing: 1:{(_bestCompetingRate >= 1 ? _bestCompetingRate : 1.0 / _bestCompetingRate):F4} {offered.BaseName} per {wanted.BaseName}");
        ImGui.Text($"Suggested: 1:{(_suggestedRate >= 1 ? _suggestedRate : 1.0 / _suggestedRate):F4} {(Settings.SuggestAbove.Value ? "above best" : "undercut best")}");
        ImGui.SameLine();
        ImGui.Text("Suggest above best:");
        ImGui.SameLine();
        var suggestAbove = Settings.SuggestAbove.Value;
        if (ImGui.Checkbox("##mwSuggestAbove", ref suggestAbove))
        {
            Settings.SuggestAbove.Value = suggestAbove;
            RefreshSuggestion(GameController.IngameState.IngameUi.CurrencyExchangePanel);
        }

        ImGui.Separator();
        ImGui.Text("Multiply both sides (keeps ratio):");
        if (ImGui.SmallButton("x2##mwScale2"))
        {
            ScaleQty(2);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("x10##mwScale10"))
        {
            ScaleQty(10);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Use suggested##mwSuggested"))
        {
            RefreshSuggestion(GameController.IngameState.IngameUi.CurrencyExchangePanel);
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Aggressive##mwAggressive"))
        {
            ComputeSuggestion(_bestCompetingRate, Settings.PriceOffset.Value, 10.0, Settings.SuggestAbove.Value); // aggressive: nearest 0.1 (direction per toggle)
        }

        ImGui.SameLine();
        if (ImGui.SmallButton("Refresh##mwRefresh"))
        {
            var refreshPanel = GameController.IngameState.IngameUi.CurrencyExchangePanel;
            if (refreshPanel is { IsVisible: true })
            {
                RefreshSuggestion(refreshPanel);
            }
        }

        ImGui.Separator();

        var applyDisabled = _isApplying;
        if (applyDisabled)
        {
            ImGui.BeginDisabled();
        }

        if (ImGui.Button("Apply to real panels##mwApplyBtn", new Vector2(160, 0)))
        {
            _ = ApplyToRealPanels(_wantQty, _haveQty);
        }

        if (applyDisabled)
        {
            ImGui.EndDisabled();
        }

        ImGui.SameLine();
        ImGui.TextColored(_isApplying ? new System.Numerics.Vector4(1, 1, 0, 1) : (_applyStatus.Contains("failed", StringComparison.OrdinalIgnoreCase) ? new System.Numerics.Vector4(1, 0.3f, 0.3f, 1) : new System.Numerics.Vector4(0.6f, 1, 0.6f, 1)), _applyStatus);

        ImGui.Text($"Real panel : {realWant} {wanted.BaseName} / {realHave} {offered.BaseName}");
        ImGui.Text($"Fake offer : {_wantQty} {wanted.BaseName} = {_haveQty} {offered.BaseName}");
    }

    private void ScaleQty(int factor)
    {
        _wantQty = Math.Max(1, _wantQty * factor);
        _haveQty = Math.Max(1, _haveQty * factor);
    }

    private async Task ApplyToRealPanels(int wantQty, int haveQty)
    {
        if (_isApplying)
        {
            _applyStatus = "Already applying...";
            return;
        }

        _isApplying = true;
        _applyStatus = "Applying to real panels...";
        try
        {
            var panel = GameController.IngameState.IngameUi.CurrencyExchangePanel;
            var window = GameController.Window.GetWindowRectangle();

            await TypeIntoInput(panel.WantedItemCountInput, window, wantQty);
            await TypeIntoInput(panel.OfferedItemCountInput, window, haveQty);

            _applyStatus = $"Applied: {wantQty} want / {haveQty} have";
        }
        catch (Exception ex)
        {
            _applyStatus = "Apply failed: " + ex.Message;
        }
        finally
        {
            _isApplying = false;
        }
    }

    private async Task TypeIntoInput(dynamic input, SharpDX.RectangleF window, int value)
    {
        var rect = input.GetClientRect();
        var centerX = window.X + rect.X + rect.Width / 2f;
        var centerY = window.Y + rect.Y + rect.Height / 2f;

        await MoveMouseHumanized(new Vector2(centerX, centerY));
        await LeftClickHumanized();
        await RandomDelay(80, 160);

        System.Windows.Forms.SendKeys.SendWait("^a");
        await RandomDelay(50, 100);

        System.Windows.Forms.SendKeys.SendWait(value.ToString());
        await RandomDelay(80, 140);
    }

    private async Task MoveMouseHumanized(Vector2 targetScreenPos, float maxOffsetPx = 4f)
    {
        System.Drawing.Point current;
        try
        {
            current = System.Windows.Forms.Cursor.Position;
        }
        catch
        {
            current = new System.Drawing.Point((int)targetScreenPos.X, (int)targetScreenPos.Y);
        }

        var start = new Vector2(current.X, current.Y);
        var distanceX = targetScreenPos.X - start.X;
        var distanceY = targetScreenPos.Y - start.Y;
        var distance = MathF.Sqrt(distanceX * distanceX + distanceY * distanceY);

        var steps = Math.Max(8, Math.Min(25, (int)(distance / 20f)));
        var totalMs = NextDelay(120, 300);

        for (var i = 1; i <= steps; i++)
        {
            var t = i / (float)steps;
            var eased = t < 0.5f ? 2f * t * t : 1f - MathF.Pow(-2f * t + 2f, 2f) / 2f;
            var x = start.X + distanceX * eased + NextFloat(-maxOffsetPx, maxOffsetPx);
            var y = start.Y + distanceY * eased + NextFloat(-maxOffsetPx, maxOffsetPx);
            Input.SetCursorPos(new Vector2(x, y));
            await Task.Delay(Math.Max(5, totalMs / steps));
        }

        Input.SetCursorPos(targetScreenPos);
        await Task.Delay(NextDelay(20, 50));
    }

    private async Task LeftClickHumanized()
    {
        await Task.Delay(NextDelay(18, 55));
        Input.LeftDown();
        await Task.Delay(NextDelay(30, 80));
        Input.LeftUp();
        await Task.Delay(NextDelay(50, 140));
    }

    private int NextDelay(int minInclusive, int maxInclusive)
    {
        return _rng.Next(minInclusive, maxInclusive + 1);
    }

    private float NextFloat(float minInclusive, float maxInclusive)
    {
        return (float)(_rng.NextDouble() * (maxInclusive - minInclusive) + minInclusive);
    }

    private async Task RandomDelay(int minMs, int maxMs)
    {
        await Task.Delay(NextDelay(minMs, maxMs));
    }

    private static int ParseInt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        return int.TryParse(text.Trim(), out var value) ? value : 0;
    }

    private void DrawTextMiddle(ImDrawListPtr drawList, string text, Vector2 position)
    {
        var textSizeX = ImGui.CalcTextSize(text).X;
        drawList.AddText(position - new Vector2(textSizeX / 2, 0), Color.White.ToImgui(), text);
    }
}

public static class Extensions
{
    public static string FormatNumber(this double number, int significantDigits, double maxInvertValue = 0, bool forceDecimals = false)
    {
        if (double.IsNaN(number))
        {
            return "NaN";
        }

        if (number == 0)
        {
            return "0";
        }

        if (Math.Abs(number) <= 1e-10)
        {
            return "~0";
        }

        if (Math.Abs(number) < maxInvertValue)
        {
            return $"1/{Math.Round((decimal)(1 / number), 1):#.#}";
        }

        return Math.Round((decimal)number, significantDigits).ToString($"#,##0.{new string(forceDecimals ? '0' : '#', significantDigits)}");
    }
}
