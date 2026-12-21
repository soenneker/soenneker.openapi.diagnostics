using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.OpenApi;
using Soenneker.OpenApi.Diagnostics.Analyzers.Abstract;
using Soenneker.OpenApi.Diagnostics.Models;

namespace Soenneker.OpenApi.Diagnostics.Analyzers;

public class EnumAnalyzer : IEnumAnalyzer
{
    public Task AnalyzeEnums(OpenApiDocument document, List<OpenApiDiagnosticIssue> issues)
    {
        try
        {
            AnalyzeEnumsCore(document, issues);
            return Task.CompletedTask;
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private void AnalyzeEnumsCore(OpenApiDocument document, List<OpenApiDiagnosticIssue> issues)
    {
        if (document.Components?.Schemas == null)
            return;

        var visited = new HashSet<string>();
        var path = new StringBuilder();
        foreach (var schema in document.Components.Schemas)
        {
            AnalyzeSchemaEnums(schema.Key, schema.Value, issues, visited, path);
        }
    }

    /// <summary>
    /// Analyzes enums in a specific schema and its nested schemas
    /// </summary>
    private void AnalyzeSchemaEnums(string schemaName, IOpenApiSchema schema, List<OpenApiDiagnosticIssue> issues, HashSet<string> visited, StringBuilder path)
    {
        if (schema == null) return;

        // Prevent infinite recursion by tracking visited schemas
        if (schema is OpenApiSchemaReference refSchema)
        {
            string? refPath = refSchema.Id;
            if (refPath == null)
                return;

            if (!visited.Add(refPath))
            {
                return; // Skip if we've already visited this schema
            }
        }

        int parentLength = path.Length;
        if (parentLength != 0)
            path.Append('.');
        path.Append(schemaName);

        // Check enum values
        if (schema.Enum is { Count: > 0 } values)
        {
            bool hasArray = false;
            bool hasEmptyArray = false;
            bool allBoolean = true;
            string firstType = values[0]?.GetType().Name ?? "null";
            List<string>? types = null;
            for (int i = 0; i < values.Count; i++)
            {
                JsonNode? item = values[i];
                if (item is IList<object> list)
                {
                    hasArray = true;
                    hasEmptyArray |= list.Count == 0;
                }

                if (allBoolean && item is JsonValue scalar && !scalar.TryGetValue(out bool _))
                    allBoolean = false;

                string type = item?.GetType().Name ?? "null";
                if (type != firstType && !(types ??= [firstType]).Contains(type))
                    types.Add(type);
            }

            string? currentPath = null;
            if (hasEmptyArray)
            {
                currentPath ??= path.ToString();
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Enum,
                    Code = "EMPTY_ENUM_ARRAY",
                    Message = $"Schema '{currentPath}' contains an empty enum array value",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }

            // Check for single-value enums
            if (values.Count == 1)
            {
                JsonNode? value = values[0];
                string? valueType = value?.GetType().Name ?? "null";
                
                currentPath ??= path.ToString();
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Category = DiagnosticCategory.Enum,
                    Code = "SINGLE_VALUE_ENUM",
                    Message = $"Schema '{currentPath}' has an enum with only one value ({valueType}: {value})",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }

            // Check for boolean enums
            if (allBoolean)
            {
                currentPath ??= path.ToString();
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Category = DiagnosticCategory.Enum,
                    Code = "BOOLEAN_ENUM",
                    Message = $"Schema '{currentPath}' uses an enum for boolean values - consider using type: boolean instead",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }

            // Check for nested arrays in enums
            if (hasArray)
            {
                currentPath ??= path.ToString();
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Enum,
                    Code = "NESTED_ARRAY_ENUM",
                    Message = $"Schema '{currentPath}' contains nested arrays in enum values",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }

            // Check for mixed types in enums
            if (types is not null)
            {
                currentPath ??= path.ToString();
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Enum,
                    Code = "MIXED_TYPE_ENUM",
                    Message = $"Schema '{currentPath}' has enum values of mixed types: {string.Join(", ", types)}",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
        }

        // Recursively check properties
        if (schema.Properties != null)
        {
            foreach (var property in schema.Properties)
            {
                AnalyzeSchemaEnums(property.Key, property.Value, issues, visited, path);
            }
        }

        // Check items for array types
        if (schema.Items != null)
        {
            AnalyzeSchemaEnums("items", schema.Items, issues, visited, path);
        }

        // Check allOf
        if (schema.AllOf != null)
        {
            for (int i = 0; i < schema.AllOf.Count; i++)
            {
                AnalyzeSchemaEnums($"allOf[{i}]", schema.AllOf[i], issues, visited, path);
            }
        }

        // Check oneOf
        if (schema.OneOf != null)
        {
            for (int i = 0; i < schema.OneOf.Count; i++)
            {
                AnalyzeSchemaEnums($"oneOf[{i}]", schema.OneOf[i], issues, visited, path);
            }
        }

        // Check anyOf
        if (schema.AnyOf != null)
        {
            for (int i = 0; i < schema.AnyOf.Count; i++)
            {
                AnalyzeSchemaEnums($"anyOf[{i}]", schema.AnyOf[i], issues, visited, path);
            }
        }

        path.Length = parentLength;
    }
}
