using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnderMineApi.DTOs;
using UnderMineApi.Models;

namespace UnderMineApi.Services;

internal static class ApplicationAnswerValidator
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static ApplicationQuestionConfigDto ParseConfig(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new ApplicationQuestionConfigDto();

        try
        {
            return JsonSerializer.Deserialize<ApplicationQuestionConfigDto>(json, ConfigJsonOptions)
                   ?? new ApplicationQuestionConfigDto();
        }
        catch (JsonException)
        {
            return new ApplicationQuestionConfigDto();
        }
    }

    public static (ApplicationQuestionConfigDto Config, string Json) NormalizeConfig(
        string questionType,
        ApplicationQuestionConfigDto? input)
    {
        var source = input ?? new ApplicationQuestionConfigDto();
        if (source.Extra != null && source.Extra.Count > 0)
            throw Invalid("Question configuration contains unsupported fields.");

        var config = new ApplicationQuestionConfigDto();
        switch (questionType)
        {
            case ApplicationQuestionTypes.Text:
                EnsureOnlyFields(source, nameof(source.MinLength), nameof(source.MaxLength));
                config.MinLength = source.MinLength ?? 0;
                config.MaxLength = source.MaxLength ?? 4000;
                if (config.MinLength < 0 || config.MaxLength < 1 || config.MaxLength > 10000)
                    throw Invalid("Text length limits must be between 0 and 10000.");
                if (config.MinLength > config.MaxLength)
                    throw Invalid("minLength cannot exceed maxLength.");
                break;

            case ApplicationQuestionTypes.Number:
                EnsureOnlyFields(source, nameof(source.Min), nameof(source.Max), nameof(source.IntegerOnly));
                config.Min = source.Min;
                config.Max = source.Max;
                config.IntegerOnly = source.IntegerOnly ?? false;
                if (config.Min.HasValue && config.Max.HasValue && config.Min > config.Max)
                    throw Invalid("min cannot exceed max.");
                break;

            case ApplicationQuestionTypes.SingleChoice:
                EnsureOnlyFields(source, nameof(source.Options));
                config.Options = NormalizeOptions(source.Options);
                break;

            case ApplicationQuestionTypes.MultiChoice:
                EnsureOnlyFields(
                    source,
                    nameof(source.Options),
                    nameof(source.MinSelected),
                    nameof(source.MaxSelected));
                config.Options = NormalizeOptions(source.Options);
                config.MinSelected = source.MinSelected ?? 0;
                config.MaxSelected = source.MaxSelected ?? config.Options.Count;
                if (config.MinSelected < 0 ||
                    config.MaxSelected < 1 ||
                    config.MinSelected > config.MaxSelected ||
                    config.MaxSelected > config.Options.Count)
                {
                    throw Invalid("Selection limits must be within the available options.");
                }
                break;

            case ApplicationQuestionTypes.Confirm:
                EnsureOnlyFields(source);
                break;

            case ApplicationQuestionTypes.Rating:
                EnsureOnlyFields(
                    source,
                    nameof(source.Min),
                    nameof(source.Max),
                    nameof(source.MinLabel),
                    nameof(source.MaxLabel));
                config.Min = source.Min ?? 1;
                config.Max = source.Max ?? 5;
                if (config.Min != 1 || (config.Max != 5 && config.Max != 10))
                    throw Invalid("Rating scale must be 1-5 or 1-10.");
                config.MinLabel = NormalizeRatingLabel(source.MinLabel, "minLabel");
                config.MaxLabel = NormalizeRatingLabel(source.MaxLabel, "maxLabel");
                break;
        }

        return (config, JsonSerializer.Serialize(config, ConfigJsonOptions));
    }

    public static string ValidateAnswer(
        ApplicationQuestion question,
        ApplicationQuestionConfigDto? configOverride,
        JsonElement? value,
        out string answerText,
        out string answerJson)
    {
        var config = configOverride ?? ParseConfig(question.ConfigJson);
        var present = value.HasValue &&
                      value.Value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
                      !(value.Value.ValueKind == JsonValueKind.String &&
                        string.IsNullOrWhiteSpace(value.Value.GetString()));

        if (!present)
        {
            if (question.IsRequired)
                throw Invalid($"Question {question.Id} requires an answer.");

            answerText = string.Empty;
            answerJson = "null";
            return answerJson;
        }

        var element = value!.Value;
        switch (question.QuestionType)
        {
            case ApplicationQuestionTypes.Text:
            {
                if (element.ValueKind != JsonValueKind.String)
                    throw Invalid($"Question {question.Id} expects a text value.");
                var text = element.GetString()!.Trim();
                var min = config.MinLength ?? 0;
                var max = config.MaxLength ?? 4000;
                if (text.Length < min || text.Length > max)
                    throw Invalid($"Question {question.Id} text length must be between {min} and {max} characters.");
                answerText = text;
                answerJson = JsonSerializer.Serialize(text);
                return answerJson;
            }

            case ApplicationQuestionTypes.Number:
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetDecimal(out var number))
                    throw Invalid($"Question {question.Id} expects a numeric value.");
                if (config.IntegerOnly == true && decimal.Truncate(number) != number)
                    throw Invalid($"Question {question.Id} expects an integer.");
                if (config.Min.HasValue && number < config.Min.Value)
                    throw Invalid($"Question {question.Id} is below the minimum value.");
                if (config.Max.HasValue && number > config.Max.Value)
                    throw Invalid($"Question {question.Id} is above the maximum value.");
                answerText = number.ToString(CultureInfo.InvariantCulture);
                answerJson = JsonSerializer.Serialize(number);
                return answerJson;
            }

            case ApplicationQuestionTypes.SingleChoice:
            {
                if (element.ValueKind != JsonValueKind.String)
                    throw Invalid($"Question {question.Id} expects a single option value.");
                var selected = element.GetString() ?? string.Empty;
                var option = (config.Options ?? new()).FirstOrDefault(
                    o => string.Equals(o.Value, selected, StringComparison.Ordinal));
                if (option == null)
                    throw Invalid($"Question {question.Id} contains an unknown option.");
                answerText = option.Label;
                answerJson = JsonSerializer.Serialize(option.Value);
                return answerJson;
            }

            case ApplicationQuestionTypes.MultiChoice:
            {
                if (element.ValueKind != JsonValueKind.Array)
                    throw Invalid($"Question {question.Id} expects an array of options.");
                var selected = new List<string>();
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw Invalid($"Question {question.Id} contains a non-string option.");
                    var raw = item.GetString() ?? string.Empty;
                    if (selected.Contains(raw, StringComparer.Ordinal))
                        throw Invalid($"Question {question.Id} contains duplicate options.");
                    selected.Add(raw);
                }

                var options = config.Options ?? new();
                var labels = new List<string>(selected.Count);
                foreach (var raw in selected)
                {
                    var option = options.FirstOrDefault(o => string.Equals(o.Value, raw, StringComparison.Ordinal));
                    if (option == null)
                        throw Invalid($"Question {question.Id} contains an unknown option.");
                    labels.Add(option.Label);
                }

                var min = config.MinSelected ?? (question.IsRequired ? 1 : 0);
                var max = config.MaxSelected ?? Math.Max(options.Count, min);
                if (question.IsRequired && selected.Count == 0)
                    throw Invalid($"Question {question.Id} requires at least one selected option.");
                if (selected.Count < min || selected.Count > max)
                    throw Invalid($"Question {question.Id} selection count must be between {min} and {max}.");

                answerText = string.Join(", ", labels);
                answerJson = JsonSerializer.Serialize(selected);
                return answerJson;
            }

            case ApplicationQuestionTypes.Confirm:
            {
                if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw Invalid($"Question {question.Id} expects a boolean value.");
                var confirmed = element.GetBoolean();
                if (question.IsRequired && !confirmed)
                    throw Invalid($"Question {question.Id} must be confirmed.");
                answerText = confirmed ? "true" : "false";
                answerJson = confirmed ? "true" : "false";
                return answerJson;
            }

            case ApplicationQuestionTypes.Rating:
            {
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var rating))
                    throw Invalid($"Question {question.Id} expects an integer rating value.");
                var max = (int)(config.Max ?? 5);
                if (rating < 1 || rating > max)
                    throw Invalid($"Question {question.Id} rating must be between 1 and {max}.");
                answerText = rating.ToString(CultureInfo.InvariantCulture);
                answerJson = JsonSerializer.Serialize(rating);
                return answerJson;
            }

            default:
                throw Invalid($"Question {question.Id} has an unsupported type.");
        }
    }

    private static List<ApplicationQuestionOptionDto> NormalizeOptions(
        List<ApplicationQuestionOptionDto>? input)
    {
        if (input == null || input.Count == 0)
            throw Invalid("Choice questions require at least one option.");
        if (input.Count > 100)
            throw Invalid("Choice questions can have at most 100 options.");

        var result = new List<ApplicationQuestionOptionDto>(input.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in input)
        {
            var value = (raw?.Value ?? string.Empty).Trim();
            var label = (raw?.Label ?? string.Empty).Trim();
            if (value.Length is < 1 or > 100 || value.Any(char.IsControl))
                throw Invalid("Option value must be 1-100 printable characters.");
            if (label.Length is < 1 or > 200 || label.Any(char.IsControl))
                throw Invalid("Option label must be 1-200 printable characters.");
            if (!seen.Add(value))
                throw Invalid("Option values must be unique.");
            result.Add(new ApplicationQuestionOptionDto { Value = value, Label = label });
        }

        return result;
    }

    private static void EnsureOnlyFields(ApplicationQuestionConfigDto config, params string[] allowed)
    {
        var allowedSet = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (config.MinLength.HasValue && !allowedSet.Contains(nameof(config.MinLength)))
            throw Invalid("minLength is not allowed for this question type.");
        if (config.MaxLength.HasValue && !allowedSet.Contains(nameof(config.MaxLength)))
            throw Invalid("maxLength is not allowed for this question type.");
        if (config.Min.HasValue && !allowedSet.Contains(nameof(config.Min)))
            throw Invalid("min is not allowed for this question type.");
        if (config.Max.HasValue && !allowedSet.Contains(nameof(config.Max)))
            throw Invalid("max is not allowed for this question type.");
        if (config.IntegerOnly.HasValue && !allowedSet.Contains(nameof(config.IntegerOnly)))
            throw Invalid("integerOnly is not allowed for this question type.");
        if (config.MinSelected.HasValue && !allowedSet.Contains(nameof(config.MinSelected)))
            throw Invalid("minSelected is not allowed for this question type.");
        if (config.MaxSelected.HasValue && !allowedSet.Contains(nameof(config.MaxSelected)))
            throw Invalid("maxSelected is not allowed for this question type.");
        if (config.Options != null && !allowedSet.Contains(nameof(config.Options)))
            throw Invalid("options are not allowed for this question type.");
        if (config.MinLabel != null && !allowedSet.Contains(nameof(config.MinLabel)))
            throw Invalid("minLabel is not allowed for this question type.");
        if (config.MaxLabel != null && !allowedSet.Contains(nameof(config.MaxLabel)))
            throw Invalid("maxLabel is not allowed for this question type.");
    }

    private static string? NormalizeRatingLabel(string? raw, string field)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var label = raw.Trim();
        if (label.Length > 80 || label.Any(char.IsControl))
            throw Invalid($"{field} must be at most 80 printable characters.");
        return label;
    }

    private static ApplicationOperationException Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "APPLICATION_VALIDATION_FAILED", message);
}
