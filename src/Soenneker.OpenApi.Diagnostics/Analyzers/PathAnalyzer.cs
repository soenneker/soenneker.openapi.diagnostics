using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.OpenApi;
using Soenneker.OpenApi.Diagnostics.Analyzers.Abstract;
using Soenneker.OpenApi.Diagnostics.Models;

namespace Soenneker.OpenApi.Diagnostics.Analyzers;

public class PathAnalyzer : IPathAnalyzer
{
    public Task AnalyzePaths(OpenApiDocument document, List<OpenApiDiagnosticIssue> issues)
    {
        try
        {
            AnalyzePathsCore(document, issues);
            return Task.CompletedTask;
        }
        catch (Exception exception)
        {
            return Task.FromException(exception);
        }
    }

    private void AnalyzePathsCore(OpenApiDocument document, List<OpenApiDiagnosticIssue> issues)
    {
        if (document.Paths == null || !document.Paths.Any())
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Path,
                Code = "NO_PATHS",
                Message = "No paths defined in the OpenAPI document",
                Location = "paths"
            });
            return;
        }

        foreach (KeyValuePair<string, IOpenApiPathItem> path in document.Paths)
        {
            AnalyzePath(path.Key, path.Value, issues);
        }
    }

    /// <summary>
    /// Analyzes a specific path and its operations
    /// </summary>
    private void AnalyzePath(string path, IOpenApiPathItem pathItem, List<OpenApiDiagnosticIssue> issues)
    {
        // Check path format
        if (!IsValidPathFormat(path))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Path,
                Code = "INVALID_PATH_FORMAT",
                Message = $"Path '{path}' has an invalid format",
                Location = $"paths.{path}",
                ComponentName = path,
                ComponentType = "path"
            });
        }

        // Check for duplicate parameters
        foreach (string? paramName in DuplicateNames(pathItem.Parameters))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Path,
                Code = "DUPLICATE_PARAMETER",
                Message = $"Path '{path}' has duplicate parameter '{paramName}'",
                Location = $"paths.{path}.parameters",
                ComponentName = path,
                ComponentType = "path"
            });
        }

        // Check operations
        if (pathItem.Operations == null || !pathItem.Operations.Any())
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Warning,
                Category = DiagnosticCategory.Path,
                Code = "NO_OPERATIONS",
                Message = $"Path '{path}' has no operations defined",
                Location = $"paths.{path}",
                ComponentName = path,
                ComponentType = "path"
            });
        }

        foreach (KeyValuePair<HttpMethod, OpenApiOperation> operation in pathItem.Operations ?? [])
        {
            AnalyzeOperation(path, operation.Key, operation.Value, issues);
        }
    }

    /// <summary>
    /// Analyzes a specific operation
    /// </summary>
    private void AnalyzeOperation(string path, HttpMethod httpMethod, OpenApiOperation operation, List<OpenApiDiagnosticIssue> issues)
    {
        string methodString = httpMethod.ToString().ToLowerInvariant();
        // Check operation ID
        if (string.IsNullOrEmpty(operation.OperationId))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Warning,
                Category = DiagnosticCategory.Operation,
                Code = "MISSING_OPERATION_ID",
                Message = $"Operation {methodString} on path '{path}' is missing an operationId",
                Location = $"paths.{path}.{methodString}",
                ComponentName = path,
                ComponentType = "operation"
            });
        }
        else if (!IsValidOperationId(operation.OperationId))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Warning,
                Category = DiagnosticCategory.Operation,
                Code = "INVALID_OPERATION_ID",
                Message = $"Operation ID '{operation.OperationId}' contains invalid characters",
                Location = $"paths.{path}.{methodString}",
                ComponentName = path,
                ComponentType = "operation"
            });
        }

        // Check for duplicate parameters
        foreach (string? paramName in DuplicateNames(operation.Parameters))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Operation,
                Code = "DUPLICATE_PARAMETER",
                Message = $"Operation {methodString} on path '{path}' has duplicate parameter '{paramName}'",
                Location = $"paths.{path}.{methodString}.parameters",
                ComponentName = path,
                ComponentType = "operation"
            });
        }

        // Check responses
        if (operation.Responses == null || !operation.Responses.Any())
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Operation,
                Code = "NO_RESPONSES",
                Message = $"Operation {methodString} on path '{path}' has no responses defined",
                Location = $"paths.{path}.{methodString}",
                ComponentName = path,
                ComponentType = "operation"
            });
        }
        else if (!operation.Responses.ContainsKey("200") && !operation.Responses.ContainsKey("201") && !operation.Responses.ContainsKey("204"))
        {
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Warning,
                Category = DiagnosticCategory.Operation,
                Code = "NO_SUCCESS_RESPONSE",
                Message = $"Operation {methodString} on path '{path}' has no success response (200, 201, or 204)",
                Location = $"paths.{path}.{methodString}.responses",
                ComponentName = path,
                ComponentType = "operation"
            });
        }
    }

    private static IEnumerable<string?> DuplicateNames(IList<IOpenApiParameter>? parameters)
    {
        if (parameters is not { Count: > 1 }) return [];
        var counts = new Dictionary<ValueTuple<string?>, int>(parameters.Count);
        foreach (IOpenApiParameter parameter in parameters)
        {
            var key = ValueTuple.Create(parameter.Name);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        if (counts.Count == parameters.Count) return [];
        return counts.Where(static pair => pair.Value > 1).Select(static pair => pair.Key.Item1);
    }

    private static bool IsValidPathFormat(string path)
    {
        if (string.IsNullOrEmpty(path) || path[0] != '/') return false;
        ReadOnlySpan<char> value = path;
        foreach (Range range in value.Split('/'))
        {
            ReadOnlySpan<char> segment = value[range];
            if (segment.IsEmpty) continue;
            if (segment[0] == '{' && segment[^1] == '}')
            {
                if (segment.Length == 2) return false;
            }
            else if (segment.IndexOfAny('{', '}') >= 0) return false;
        }
        return true;
    }

    private bool IsValidOperationId(string operationId)
    {
        if (string.IsNullOrEmpty(operationId)) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(operationId, "^[a-zA-Z][a-zA-Z0-9_]*$");
    }
}
