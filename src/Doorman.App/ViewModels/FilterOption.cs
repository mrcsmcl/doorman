namespace Doorman.App.ViewModels;

/// <summary>One choice in a filter ComboBox. <see cref="Value"/> null means "all".</summary>
public sealed record FilterOption<T>(T Value, string Text);
