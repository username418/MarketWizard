using ExileCore.Shared.Interfaces;
using ExileCore.Shared.Nodes;

namespace MarketWizard;

public class MarketWizardSettings : ISettings
{
    //Mandatory setting to allow enabling/disabling your plugin
    public ToggleNode Enable { get; set; } = new ToggleNode(false);

    public ToggleNode EnableFakePanels { get; set; } = new ToggleNode(true);

    public RangeNode<float> GraphPadding { get; set; } = new RangeNode<float>(20, 0, 100);
    public RangeNode<float> GraphHeight { get; set; } = new RangeNode<float>(100, 0, 1000);

    public RangeNode<int> MaxSpreadDepth { get; set; } = new RangeNode<int>(100, 1, 10000);

    //How many units above the best competing offer the suggested price should be.
    public RangeNode<int> PriceOffset { get; set; } = new RangeNode<int>(1, -100, 1000);

    //Default wanted quantity when a new currency pair is detected.
    public RangeNode<int> DefaultWantQty { get; set; } = new RangeNode<int>(1, 1, 1_000_000);

    //Ignore order-book listings whose count is below this % of the max count
    //(filters lone whale/small-count outliers before picking best competing price).
    public RangeNode<int> MinListedCountPct { get; set; } = new RangeNode<int>(1, 0, 100);

    //When true the suggested offer goes ABOVE the best competing price; when false
    // (default) it goes BELOW (undercut).
    public ToggleNode SuggestAbove { get; set; } = new ToggleNode(false);
}
