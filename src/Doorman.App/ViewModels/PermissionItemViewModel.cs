using CommunityToolkit.Mvvm.ComponentModel;
using Doorman.App.Services;
using Doorman.Core;

namespace Doorman.App.ViewModels;

/// <summary>One card of the Permissões screen: Permitir and Pedir aprovação for one <see cref="SqlPermission"/>.</summary>
public sealed partial class PermissionItemViewModel : ObservableObject
{
    private readonly Action _changed;
    private bool _loading;

    public PermissionItemViewModel(SqlPermission permission, Action changed)
    {
        Permission = permission;
        _changed = changed;
        Title = Loc.Enum(permission);
        Description = Loc.Get("Permissions", "Perm_" + permission);
        Glyph = GlyphFor(permission);
        Note = permission switch
        {
            SqlPermission.Ddl => Loc.Get("Permissions", "NoteDdl"),
            SqlPermission.ProceduralCode => Loc.Get("Permissions", "NoteProcedural"),
            SqlPermission.MultipleStatements => Loc.Get("Permissions", "NoteMultiple"),
            _ => "",
        };
    }

    public SqlPermission Permission { get; }

    public string Title { get; }

    public string Description { get; }

    public string Glyph { get; }

    /// <summary>Warning for DDL, code blocks and multiple statements; empty for the others.</summary>
    public string Note { get; }

    [ObservableProperty]
    public partial bool IsAllowed { get; set; }

    [ObservableProperty]
    public partial bool RequiresApproval { get; set; }

    /// <summary>Sets the card from a stored rule without reporting a change.</summary>
    internal void Load(PermissionRule rule)
    {
        _loading = true;
        try
        {
            IsAllowed = rule.IsAllowed;
            RequiresApproval = rule.RequiresApproval;
        }
        finally
        {
            _loading = false;
        }
    }

    internal PermissionRule ToRule() => new(IsAllowed, RequiresApproval);

    /// <summary>Turning Permitir on checks Pedir aprovação by default (PLAN section 7).</summary>
    partial void OnIsAllowedChanged(bool value)
    {
        if (_loading)
        {
            return;
        }

        if (value)
        {
            _loading = true;
            RequiresApproval = true;
            _loading = false;
        }

        _changed();
    }

    partial void OnRequiresApprovalChanged(bool value)
    {
        if (!_loading)
        {
            _changed();
        }
    }

    private static string GlyphFor(SqlPermission permission) => permission switch
    {
        SqlPermission.Insert => "",
        SqlPermission.Update => "",
        SqlPermission.Delete => "",
        SqlPermission.Merge => "",
        SqlPermission.Ddl => "",
        SqlPermission.ProceduralCode => "",
        SqlPermission.MultipleStatements => "",
        SqlPermission.RowLocking => "",
        _ => "",
    };
}
