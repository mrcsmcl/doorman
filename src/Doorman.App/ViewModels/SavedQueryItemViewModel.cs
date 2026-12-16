using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Doorman.App.Services;
using Doorman.App.Views.Shared;
using Doorman.Core;
using Doorman.Gateway;
using Microsoft.UI.Xaml.Media;

namespace Doorman.App.ViewModels;

/// <summary>One saved-query card on the Consultas salvas screen.</summary>
public sealed partial class SavedQueryItemViewModel : ObservableObject
{
    private const int SqlPreviewLength = 140;

    private readonly SavedQueriesViewModel _owner;

    internal SavedQueryItemViewModel(SavedQueriesViewModel owner, SavedQuery query, ConnectionProfile? connection)
    {
        _owner = owner;
        Id = query.Id;
        Update(query, connection);
    }

    public Guid Id { get; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Description { get; set; } = "";

    [ObservableProperty]
    public partial string ConnectionName { get; set; } = "";

    [ObservableProperty]
    public partial string EnvironmentText { get; set; } = "";

    [ObservableProperty]
    public partial Brush EnvironmentBackground { get; set; } = null!;

    [ObservableProperty]
    public partial Brush EnvironmentForeground { get; set; } = null!;

    /// <summary>First characters of the SQL, on one line.</summary>
    [ObservableProperty]
    public partial string SqlPreview { get; set; } = "";

    [ObservableProperty]
    public partial string ParametersText { get; set; } = "";

    /// <summary>True while the user switched approval off and the SQL is still the one that was approved.</summary>
    [ObservableProperty]
    public partial bool SkipsApproval { get; set; }

    internal void Update(SavedQuery query, ConnectionProfile? connection)
    {
        Name = query.Name;
        Description = query.Description;
        ConnectionName = connection?.Name ?? Loc.Get("SavedQueries", "ConnectionMissing");
        var environment = connection?.Environment ?? EnvironmentKind.Development;
        EnvironmentText = connection is null ? "" : Loc.Enum(environment);
        EnvironmentBackground = UiBindings.EnvironmentBackground(environment);
        EnvironmentForeground = UiBindings.EnvironmentForeground(environment);
        SqlPreview = Preview(query.Sql);
        ParametersText = query.Parameters.Count == 0
            ? Loc.Get("SavedQueries", "NoParameters")
            : Loc.Format("SavedQueries", "ParametersList", string.Join(", ", query.Parameters.Select(parameter => parameter.Name)));
        SkipsApproval = SavedQueryBinder.SkipsApproval(query);
    }

    private static string Preview(string sql)
    {
        var line = string.Join(' ', sql.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return line.Length <= SqlPreviewLength ? line : line[..SqlPreviewLength] + "…";
    }

    [RelayCommand]
    private void Edit() => _owner.RequestEdit(this);

    [RelayCommand]
    private void OpenInConsole() => _owner.RequestOpenInConsole(this);

    [RelayCommand]
    private void Delete() => _owner.RequestDelete(this);
}
