namespace LogReader.App.ViewModels;

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using LogReader.Core;
using LogReader.Core.Models;

public partial class ReplacementPatternViewModel : ObservableObject
{
    public ReplacementPatternViewModel()
    {
        OnNameChanged(_name);
        OnReplacePatternChanged(_replacePattern);
    }

    [ObservableProperty]
    private string _id = Guid.NewGuid().ToString();

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _findPattern = string.Empty;

    [ObservableProperty]
    private bool _isRegex;

    [ObservableProperty]
    private string _replacePattern = string.Empty;

    [ObservableProperty]
    private string _dailyFilenameDateFormat = string.Empty;

    [ObservableProperty]
    private string _nameError = string.Empty;

    [ObservableProperty]
    private string _findPatternError = string.Empty;

    [ObservableProperty]
    private string _replacePatternError = string.Empty;

    public bool HasErrors => IsNameInvalid || IsFindPatternInvalid || IsReplacePatternInvalid;

    public bool IsNameInvalid => !string.IsNullOrEmpty(NameError);

    public bool IsFindPatternInvalid => !string.IsNullOrEmpty(FindPatternError);

    public bool IsReplacePatternInvalid => !string.IsNullOrEmpty(ReplacePatternError);

    public string ValidationError => IsFindPatternInvalid ? FindPatternError : IsNameInvalid ? NameError : ReplacePatternError;

    partial void OnNameChanged(string value)
    {
        NameError = string.IsNullOrWhiteSpace(value)
            ? "Name is required."
            : string.Empty;
    }

    partial void OnFindPatternChanged(string value) => ValidateFindPattern();

    partial void OnIsRegexChanged(bool value) => ValidateFindPattern();

    partial void OnDailyFilenameDateFormatChanged(string value) => ValidateFindPattern();

    private void ValidateFindPattern()
    {
        var regexError = IsRegex ? DateRollingRegex.Validate(FindPattern) : null;
        FindPatternError = regexError ?? DailyFilenameResolver.ValidateRule(ToModel()) ?? string.Empty;
    }

    partial void OnReplacePatternChanged(string value)
    {
        ReplacePatternError = ReplacementTokenParser.Validate(value) ?? string.Empty;
    }

    partial void OnNameErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(IsNameInvalid));
        OnPropertyChanged(nameof(ValidationError));
    }

    partial void OnFindPatternErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(IsFindPatternInvalid));
        OnPropertyChanged(nameof(ValidationError));
    }

    partial void OnReplacePatternErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(IsReplacePatternInvalid));
        OnPropertyChanged(nameof(ValidationError));
    }

    public ReplacementPattern ToModel() => new()
    {
        Id = Id,
        Name = Name,
        FindPattern = FindPattern,
        IsRegex = IsRegex,
        DailyFilenameDateFormat = string.IsNullOrWhiteSpace(DailyFilenameDateFormat) ? null : DailyFilenameDateFormat.Trim(),
        ReplacePattern = ReplacePattern
    };

    public static ReplacementPatternViewModel FromModel(ReplacementPattern model) => new()
    {
        Id = model.Id,
        Name = model.Name,
        FindPattern = model.FindPattern,
        IsRegex = model.IsRegex,
        DailyFilenameDateFormat = model.DailyFilenameDateFormat ?? string.Empty,
        ReplacePattern = model.ReplacePattern
    };
}
