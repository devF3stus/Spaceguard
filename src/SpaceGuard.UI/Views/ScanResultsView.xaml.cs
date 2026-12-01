using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SpaceGuard.UI.ViewModels;

namespace SpaceGuard.UI.Views;

public partial class ScanResultsView : UserControl
{
    public ScanResultsView()
    {
        InitializeComponent();
    }

    private void Segment_MouseEnter(object sender, MouseEventArgs e)
    {
        if (DataContext is ScanResultsViewModel vm &&
            sender is FrameworkElement { DataContext: StorageSegmentViewModel segment })
        {
            vm.HoveredCategory = segment.Category;
        }
    }

    private void Segment_MouseLeave(object sender, MouseEventArgs e)
    {
        if (DataContext is ScanResultsViewModel vm)
            vm.HoveredCategory = null;
    }
}

public sealed class ResultRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? CategoryHeaderTemplate { get; set; }
    public DataTemplate? SelectableItemTemplate { get; set; }
    public DataTemplate? ProtectedItemTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is not ResultRowViewModel row)
            return base.SelectTemplate(item, container);

        return row.Kind switch
        {
            ResultRowKind.CategoryHeader => CategoryHeaderTemplate,
            _ when row.IsProtected => ProtectedItemTemplate,
            _ => SelectableItemTemplate
        };
    }
}

/// <summary>Horizontally arranges child elements proportional to <see cref="WeightProperty"/>.</summary>
public sealed class ProportionalBarPanel : Panel
{
    public static readonly DependencyProperty WeightProperty =
        DependencyProperty.RegisterAttached(
            "Weight",
            typeof(double),
            typeof(ProportionalBarPanel),
            new FrameworkPropertyMetadata(1.0, FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

    public static double GetWeight(DependencyObject obj) => (double)obj.GetValue(WeightProperty);
    public static void SetWeight(DependencyObject obj, double value) => obj.SetValue(WeightProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        double maxHeight = 0;
        double width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        double totalWeight = Math.Max(0.001, InternalChildren.Cast<UIElement>().Sum(GetWeight));

        foreach (UIElement child in InternalChildren)
        {
            double childWidth = Math.Max(0, width * (GetWeight(child) / totalWeight));
            child.Measure(new Size(childWidth, availableSize.Height));
            if (child.DesiredSize.Height > maxHeight)
                maxHeight = child.DesiredSize.Height;
        }

        return new Size(width, maxHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double totalWeight = Math.Max(0.001, InternalChildren.Cast<UIElement>().Sum(GetWeight));
        double x = 0;

        for (int i = 0; i < InternalChildren.Count; i++)
        {
            UIElement child = InternalChildren[i];
            double w = i == InternalChildren.Count - 1
                ? Math.Max(0, finalSize.Width - x)
                : Math.Max(0, finalSize.Width * (GetWeight(child) / totalWeight));

            child.Arrange(new Rect(x, 0, w, finalSize.Height));
            x += w;
        }

        return finalSize;
    }
}
