using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.OpenApi;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.OpenApi.Diagnostics.Abstract;
using Soenneker.OpenApi.Diagnostics.Models;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.PooledStringBuilders;
using Soenneker.Utils.MemoryStream.Abstract;

namespace Soenneker.OpenApi.Diagnostics;

public sealed class OpenApiDiagnostics : IOpenApiDiagnostics
{
    private readonly IFileUtil _fileUtil;
    private readonly IMemoryStreamUtil _memoryStreamUtil;

    private static readonly Regex PathParameterRegex = new(@"\{([^}]+)\}", RegexOptions.Compiled);
    private static readonly Regex ValidIdentifierRegex = new(@"^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.Compiled);

    private static readonly HashSet<string> CsharpKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while"
    };

    public OpenApiDiagnostics(IFileUtil fileUtil, IMemoryStreamUtil memoryStreamUtil)
    {
        _fileUtil = fileUtil;
        _memoryStreamUtil = memoryStreamUtil;
    }

    public async ValueTask<List<OpenApiDiagnosticIssue>> Analyze(string openApiJson)
    {
        try
        {
            using MemoryStream stream = await _memoryStreamUtil.Get(openApiJson).NoSync();
            return await Analyze(stream).NoSync();
        }
        catch (Exception ex)
        {
            var issues = new List<OpenApiDiagnosticIssue>(1);
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Structure,
                Code = "UNEXPECTED_ERROR",
                Message = $"Unexpected error: {ex.Message}",
                Location = ""
            });
            return issues;
        }
    }

    public async ValueTask<List<OpenApiDiagnosticIssue>> AnalyzeFile(string file)
    {
        string json = await _fileUtil.Read(file).NoSync();
        return await Analyze(json).NoSync();
    }

    public async Task<List<OpenApiDiagnosticIssue>> Analyze(Stream openApiStream)
    {
        var (document, diagnostic) = await OpenApiDocument.LoadAsync(openApiStream);
        if (diagnostic?.Errors is {Count: > 0})
        {
            return diagnostic.Errors.Select(error => new OpenApiDiagnosticIssue
                         {
                             Severity = DiagnosticSeverity.Error,
                             Category = DiagnosticCategory.Structure,
                             Code = "PARSE_ERROR",
                             Message = error.Message,
                             Location = error.Pointer ?? string.Empty
                         })
                         .ToList();
        }

        if (document == null)
        {
            var issues = new List<OpenApiDiagnosticIssue>(1);
            issues.Add(new OpenApiDiagnosticIssue
            {
                Severity = DiagnosticSeverity.Error,
                Category = DiagnosticCategory.Structure,
                Code = "PARSE_ERROR",
                Message = "The OpenAPI document could not be parsed.",
                Location = string.Empty
            });

            return issues;
        }

        return Analyze(document);
    }

    public async Task<List<OpenApiDiagnosticIssue>> Analyze(FileInfo fileInfo)
    {
        if (!fileInfo.Exists)
        {
            return new List<OpenApiDiagnosticIssue>
            {
                new()
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Structure,
                    Code = "FILE_NOT_FOUND",
                    Message = $"File not found: {fileInfo.FullName}"
                }
            };
        }

        await using FileStream stream = fileInfo.OpenRead();
        return await Analyze(stream);
    }

    public List<OpenApiDiagnosticIssue> Analyze(OpenApiDocument document)
    {
        try
        {
            var context = new AnalysisContext(document);
            AnalyzeDocument(context);
            return context.Issues;
        }
        catch (Exception ex)
        {
            return new List<OpenApiDiagnosticIssue>
            {
                new()
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Structure,
                    Code = "UNEXPECTED_ANALYSIS_ERROR",
                    Message = $"An unexpected error occurred during analysis: {ex.Message}",
                }
            };
        }
    }

    /// <summary>
    /// The main analysis orchestrator.
    /// </summary>
    private void AnalyzeDocument(AnalysisContext context)
    {
        AnalyzeInfo(context);
        AnalyzeServers(context);

        if (context.Document.Paths == null || !context.Document.Paths.Any())
        {
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Structure, "MISSING_PATHS", "The document must contain at least one path.", "paths");
        }
        else
        {
            AnalyzePathsAndOperations(context);
        }

        if (context.Document.Components != null)
        {
            AnalyzeComponents(context);
        }

        AnalyzeSecurity(context);
        AnalyzeTags(context);

        // These analyses depend on the full component graph being built first.
        AnalyzeCircularDependencies(context);
    }

    private void AnalyzeInfo(AnalysisContext context)
    {
        if (context.Document.Info == null)
        {
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Structure, "MISSING_INFO", "The 'info' object is required.", "info");
            return;
        }

        if (string.IsNullOrWhiteSpace(context.Document.Info.Title))
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Structure, "MISSING_TITLE", "Info object must have a 'title'.", "info.title");

        if (string.IsNullOrWhiteSpace(context.Document.Info.Version))
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Structure, "MISSING_VERSION", "Info object must have a 'version'.", "info.version");
    }

    private void AnalyzeServers(AnalysisContext context)
    {
        if (context.Document.Servers == null || !context.Document.Servers.Any())
        {
            context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Structure, "MISSING_SERVERS",
                "No 'servers' are defined. Clients may not know how to connect.", "servers");
        }
    }

    private void AnalyzePathsAndOperations(AnalysisContext context)
    {
        var pathPlaceholders = new HashSet<string>(StringComparer.Ordinal);
        var definedPathParams = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, IOpenApiPathItem> path in context.Document.Paths)
        {
            string pathKey = path.Key;
            IOpenApiPathItem pathItem = path.Value;
            string pathLocation = $"paths.{pathKey}";

            if (!pathKey.StartsWith('/'))
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Path, "INVALID_PATH_START", "Path must start with a '/' character.",
                    pathLocation);

            pathPlaceholders.Clear();
            foreach (ValueMatch match in PathParameterRegex.EnumerateMatches(pathKey))
                pathPlaceholders.Add(pathKey.Substring(match.Index + 1, match.Length - 2));

            if (pathItem.Operations == null) continue;
            foreach (KeyValuePair<HttpMethod, OpenApiOperation> operation in pathItem.Operations)
            {
                OpenApiOperation op = operation.Value;
                string opType = operation.Key.Method switch
                {
                    "GET" => "get", "POST" => "post", "PUT" => "put", "PATCH" => "patch",
                    "DELETE" => "delete", "HEAD" => "head", "OPTIONS" => "options", "TRACE" => "trace",
                    string method => method.ToLowerInvariant()
                };
                string opLocation = $"{pathLocation}.{opType}";

                AnalyzeOperation(context, op, opType, pathKey, opLocation);

                // Validate path parameters are correctly defined for the operation
                definedPathParams.Clear();
                AddPathNames(op.Parameters, definedPathParams);
                AddPathNames(pathItem.Parameters, definedPathParams);

                foreach (string missing in pathPlaceholders)
                {
                    if (definedPathParams.Contains(missing)) continue;
                    context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Path, "MISSING_PATH_PARAMETER",
                        $"Path '{pathKey}' specifies placeholder '{{{missing}}}' but it is not defined as a path parameter for the operation.", opLocation,
                        componentName: op.OperationId);
                }

                foreach (string extra in definedPathParams)
                {
                    if (pathPlaceholders.Contains(extra)) continue;
                    context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Path, "UNDEFINED_PATH_PARAMETER",
                        $"Operation defines path parameter '{extra}' but it is not present as a placeholder in the path '{pathKey}'.",
                        $"{opLocation}.parameters", componentName: op.OperationId);
                }
            }
        }
    }

    private static void AddPathNames(IList<IOpenApiParameter>? parameters, HashSet<string> names)
    {
        if (parameters == null) return;
        for (int i = 0; i < parameters.Count; i++)
        {
            IOpenApiParameter parameter = parameters[i];
            if (parameter.In == ParameterLocation.Path && !string.IsNullOrWhiteSpace(parameter.Name))
                names.Add(parameter.Name);
        }
    }

    private void AnalyzeOperation(AnalysisContext context, OpenApiOperation op, string opType, string path, string opLocation)
    {
        // OperationId
        if (string.IsNullOrWhiteSpace(op.OperationId))
        {
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "MISSING_OPERATION_ID",
                "OperationId is missing. This is required for most code generators.", opLocation);
        }
        else
        {
            if (!ValidIdentifierRegex.IsMatch(op.OperationId))
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "INVALID_OPERATION_ID",
                    $"OperationId '{op.OperationId}' contains invalid characters. Kiota requires it to be a valid method name (letters, numbers, underscores, starting with a letter).",
                    opLocation);

            if (!context.OperationIds.Add(op.OperationId))
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "DUPLICATE_OPERATION_ID",
                    $"Duplicate OperationId '{op.OperationId}'. All operationIds must be unique.", opLocation);
        }

        // Parameters
        AnalyzeParameters(context, op.Parameters, op.OperationId, opLocation);

        // Request Body
        if (op.RequestBody != null)
            AnalyzeContent(context, op.RequestBody.Content, $"{opLocation}.requestBody.content", op.OperationId, isRequest: true);

        // Responses
        AnalyzeResponses(context, op.Responses, op.OperationId, opLocation);
    }

    private void AnalyzeParameters(AnalysisContext context, IList<IOpenApiParameter>? parameters, string? operationId, string location)
    {
        if (parameters is not { Count: > 0 }) return;

        var seenParams = context.SeenParameters;
        seenParams.Clear();
        foreach (IOpenApiParameter parameter in parameters)
        {
            if (parameter is OpenApiParameterReference) continue; // Assume referenced parameters are valid.

            if (string.IsNullOrWhiteSpace(parameter.Name))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Parameter, "MISSING_PARAMETER_NAME", "Parameter is missing a 'name'.", location,
                    operationId);
                continue;
            }

            if (parameters.Count > 1 && !seenParams.Add((parameter.Name, parameter.In.GetValueOrDefault())))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Parameter, "DUPLICATE_PARAMETER",
                    $"Duplicate parameter found with name '{parameter.Name}' and location '{parameter.In}'.", location, operationId);
            }

            if (parameter.In == ParameterLocation.Path && !parameter.Required)
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Parameter, "PATH_PARAM_NOT_REQUIRED",
                    $"Path parameter '{parameter.Name}' must be marked as required.", $"{location}.parameters", operationId);

            if (parameter.Schema == null)
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Parameter, "MISSING_PARAMETER_SCHEMA",
                    $"Parameter '{parameter.Name}' is missing a 'schema'.", $"{location}.parameters", operationId);
            else if (!(parameter.Schema is OpenApiSchemaReference) && parameter.Schema.Type == JsonSchemaType.Object && parameter.Schema.Properties != null &&
                     parameter.Schema.Properties.Any())
                context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "INLINE_COMPLEX_PARAMETER_SCHEMA",
                    $"Parameter '{parameter.Name}' uses a complex inline schema. For best code generation results, define this as a reusable component in '#/components/schemas'.",
                    $"{location}.parameters", operationId);
        }
    }

    private void AnalyzeResponses(AnalysisContext context, OpenApiResponses? responses, string? operationId, string opLocation)
    {
        if (responses == null || !responses.Any())
        {
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Response, "MISSING_RESPONSES", "Operation must define at least one response.",
                opLocation, operationId);
            return;
        }

        int successCodes = 0;
        foreach (string status in responses.Keys)
        {
            if (status.StartsWith("2") && ++successCodes == 2)
                break;
        }
        if (successCodes == 0)
            context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Response, "NO_SUCCESS_RESPONSE",
                "Operation does not define any 2xx success responses.", opLocation, operationId);

        if (successCodes > 1)
            context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "MULTIPLE_SUCCESS_RESPONSES",
                "Operation defines multiple 2xx success responses. This can lead to ambiguous, weakly-typed return types (e.g., object or union types) in generated code.",
                opLocation, operationId);

        foreach (KeyValuePair<string, IOpenApiResponse> response in responses)
        {
            var responseLocation = $"{opLocation}.responses.{response.Key}";
            AnalyzeContent(context, response.Value.Content, $"{responseLocation}.content", operationId, isRequest: false);
        }
    }

    private void AnalyzeContent(AnalysisContext context, IDictionary<string, IOpenApiMediaType>? content, string location, string? operationId, bool isRequest)
    {
        if (content == null || !content.Any())
        {
            if (isRequest)
                context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Structure, "EMPTY_REQUEST_BODY_CONTENT",
                    "Request body is defined but has no content types specified.", location, operationId);
            return;
        }

        foreach (KeyValuePair<string, IOpenApiMediaType> mediaType in content)
        {
            var mediaTypeLocation = $"{location}.{mediaType.Key}";
            IOpenApiSchema? schema = mediaType.Value.Schema;

            if (schema == null)
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Schema, "MISSING_SCHEMA_IN_CONTENT",
                    $"Content type '{mediaType.Key}' is missing a schema.", mediaTypeLocation, operationId);
                continue;
            }

            // Kiota check for inline complex schemas
            if (!(schema is OpenApiSchemaReference) && schema.Type == JsonSchemaType.Object && schema.Properties != null && schema.Properties.Any())
                context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "INLINE_COMPLEX_SCHEMA",
                    "A complex schema is defined inline. For better, reusable generated code, define this in '#/components/schemas' and use a $ref.",
                    mediaTypeLocation, operationId);

            // Kiota check for binary formats
            if (schema.Type == JsonSchemaType.String && (schema.Format == "binary" || schema.Format == "byte") && mediaType.Key.ToLowerInvariant().Contains("json"))
                context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "BINARY_IN_JSON",
                    $"The schema indicates binary content ('{schema.Format}'), but the content type is '{mediaType.Key}'. Consider using 'application/octet-stream' or another binary-friendly media type.",
                    mediaTypeLocation, operationId);
        }
    }

    private void AnalyzeComponents(AnalysisContext context)
    {
        IDictionary<string, IOpenApiSchema>? schemas = context.Document.Components?.Schemas;
        if (schemas == null) return;

        var normalizedSchemaNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<string, IOpenApiSchema> schema in schemas)
        {
            string name = schema.Key;
            IOpenApiSchema schemaDef = schema.Value;
            string location = $"#/components/schemas/{name}";

            if (!ValidIdentifierRegex.IsMatch(name))
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Naming, "INVALID_SCHEMA_NAME",
                    $"Schema name '{name}' is not a valid identifier (should be letters, numbers, underscores, starting with a letter).", location, name,
                    "schema");

            if (CsharpKeywords.Contains(name.ToLowerInvariant()))
                context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "CSHARP_KEYWORD_SCHEMA_NAME",
                    $"Schema name '{name}' is a C# reserved keyword, which may cause issues during code generation.", location, name, "schema");

            string normalized = SanitizeAndConvertToPascalCase(name);
            if (normalizedSchemaNames.TryGetValue(normalized, out string? existingName))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "NORMALIZED_NAME_COLLISION",
                    $"Schema name '{name}' results in the name '{normalized}' after normalization, which conflicts with schema '{existingName}'. This will cause a type name collision in generated code.",
                    location, name, "schema");
            }
            else
            {
                normalizedSchemaNames[normalized] = name;
            }

            AnalyzeSchema(context, schemaDef, name, location);
        }
    }

    private void AnalyzeSchema(AnalysisContext context, IOpenApiSchema schema, string schemaName, string location)
    {
        if (schema == null) return;

        HashSet<string>? dependencies = null;
        if (schema.Properties != null)
        {
            foreach (var property in schema.Properties.Values)
                AddReference(property);
        }

        AddReference(schema.Items);
        AddComposition(schema.AllOf);
        AddComposition(schema.AnyOf);
        AddComposition(schema.OneOf);
        if (dependencies != null)
            context.SchemaDependencies[schemaName] = dependencies;

        void AddReference(IOpenApiSchema? candidate)
        {
            if (candidate is OpenApiSchemaReference { Id: { } id })
                (dependencies ??= new(StringComparer.Ordinal)).Add(id);
        }

        void AddComposition(IEnumerable<IOpenApiSchema>? schemas)
        {
            if (schemas == null) return;
            foreach (IOpenApiSchema item in schemas)
                AddReference(item);
        }

        // --- KIOTA-SPECIFIC AND CRITICAL CHECKS ---
        if (schema.Type == JsonSchemaType.Object && (schema.Properties == null || !schema.Properties.Any()) && schema.AdditionalProperties != null)
            context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Kiota, "UNTYPED_OBJECT_SCHEMA",
                $"Schema '{schemaName}' defines an untyped object (dictionary). This will generate a weakly-typed dictionary instead of a strong class.",
                location, schemaName, "schema");

        if (schema.Discriminator != null)
        {
            string? propName = schema.Discriminator.PropertyName;
            if (string.IsNullOrWhiteSpace(propName))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Schema, "DISCRIMINATOR_MISSING_PROPERTY_NAME",
                    $"Schema '{schemaName}' has a discriminator but it's missing a 'propertyName'.", location, schemaName, "schema");
            }
            else if (schema.Required == null || !schema.Required.Contains(propName))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "DISCRIMINATOR_PROPERTY_NOT_REQUIRED",
                    $"The discriminator property '{propName}' must be in the 'required' list for the schema '{schemaName}'. Kiota will fail without this.",
                    location, schemaName, "schema");
            }
        }
        else if (schema.OneOf != null && schema.OneOf.Any())
        {
            context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "MISSING_DISCRIMINATOR",
                $"Schema '{schemaName}' uses 'oneOf' for polymorphism but is missing a 'discriminator' object, which is required by Kiota for code generation.",
                location, schemaName, "schema");
        }

        if (schema.Properties != null)
        {
            foreach (var property in schema.Properties)
            {
                if (string.IsNullOrWhiteSpace(property.Key))
                {
                    context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "EMPTY_PROPERTY_NAME",
                        $"Schema '{schemaName}' contains a property with an empty name. This will cause code generators to crash.", $"{location}.properties",
                        schemaName, "schema");
                }
            }
        }

        if (schema.Enum != null)
        {
            if (schema.Type == JsonSchemaType.String && schema.Enum.OfType<JsonValue>()
                                                                .Any(value => value.TryGetValue(out string? text) && string.IsNullOrWhiteSpace(text)))
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Kiota, "EMPTY_ENUM_VALUE",
                    $"Enum in schema '{schemaName}' contains an empty or whitespace-only string value. This is invalid and will cause code generators to crash.",
                    location, schemaName, "schema");
            }
        }
    }

    private void AnalyzeCircularDependencies(AnalysisContext context)
    {
        if (context.SchemaDependencies.Count == 0) return;
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        var acyclicNodes = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        foreach (string node in context.SchemaDependencies.Keys)
            FindCycles(node, path, context, acyclicNodes, positions);
    }

    private bool FindCycles(string currentNode, List<string> path, AnalysisContext context, HashSet<string> acyclicNodes,
        Dictionary<string, int> positions)
    {
        if (acyclicNodes.Contains(currentNode))
            return false;

        bool reachesCycle = false;
        positions.Add(currentNode, path.Count);
        path.Add(currentNode);

        if (context.SchemaDependencies.TryGetValue(currentNode, out HashSet<string>? dependencies))
        {
            foreach (string dependency in dependencies)
            {
                if (positions.TryGetValue(dependency, out int cycleStartIndex))
                {
                    reachesCycle = true;
                    List<string> cycle = path.GetRange(cycleStartIndex, path.Count - cycleStartIndex);

                    // Create a canonical key for the cycle to report it only once
                    string canonicalKey = string.Join("->", cycle.Order());
                    if (context.ReportedCycles.Add(canonicalKey))
                    {
                        cycle.Add(dependency);
                        string cyclePath = string.Join(" -> ", cycle);
                        context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Schema, "CIRCULAR_DEPENDENCY",
                            $"Circular dependency detected: {cyclePath}. This can cause stack overflows or un-generatable code.",
                            $"#/components/schemas/{dependency}", dependency, "schema");
                    }
                }
                else
                {
                    reachesCycle |= FindCycles(dependency, path, context, acyclicNodes, positions);
                }
            }
        }

        path.RemoveAt(path.Count - 1);
        positions.Remove(currentNode);
        if (!reachesCycle)
            acyclicNodes.Add(currentNode);
        return reachesCycle;
    }

    private void AnalyzeSecurity(AnalysisContext context)
    {
        if (context.Document.Components?.SecuritySchemes == null || !context.Document.Components.SecuritySchemes.Any()) return;

        foreach (KeyValuePair<string, IOpenApiSecurityScheme> scheme in context.Document.Components.SecuritySchemes)
        {
            if (scheme.Value.Type == SecuritySchemeType.OAuth2 && scheme.Value.Flows == null)
            {
                context.AddIssue(DiagnosticSeverity.Error, DiagnosticCategory.Security, "MISSING_OAUTH_FLOWS",
                    $"OAuth2 security scheme '{scheme.Key}' must define 'flows'.", $"#/components/securitySchemes/{scheme.Key}");
            }
        }
    }

    private void AnalyzeTags(AnalysisContext context)
    {
        if (context.Document.Tags == null) return;

        var definedTags = new HashSet<string>(context.Document.Tags.Select(t => t.Name).OfType<string>(), StringComparer.Ordinal);
        if (!definedTags.Any()) return;

        foreach (OpenApiOperation op in context.Document.Paths.Values.SelectMany(p => p.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>()))
        {
            if (op.Tags == null || !op.Tags.Any())
            {
                context.AddIssue(DiagnosticSeverity.Info, DiagnosticCategory.Other, "OPERATION_UNTAGGED",
                    $"Operation '{op.OperationId}' is not associated with any tags.", $"paths", op.OperationId);
                continue;
            }

            foreach (OpenApiTagReference tag in op.Tags)
            {
                if (tag.Name != null && !definedTags.Contains(tag.Name))
                {
                    context.AddIssue(DiagnosticSeverity.Warning, DiagnosticCategory.Other, "UNDEFINED_TAG",
                        $"Operation '{op.OperationId}' uses tag '{tag.Name}' which is not defined in the global tags list.", $"paths", op.OperationId);
                }
            }
        }
    }

    /// <summary>
    /// A robust method to sanitize a string and convert it to PascalCase.
    /// It handles various separators like hyphens, underscores, and spaces.
    /// </summary>
    private static string SanitizeAndConvertToPascalCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;

        using var pascalCaseBuilder = new PooledStringBuilder();
        foreach (ValueMatch match in Regex.EnumerateMatches(name, @"\w+"))
        {
            ReadOnlySpan<char> word = name.AsSpan(match.Index, match.Length);
            pascalCaseBuilder.Append(char.ToUpperInvariant(word[0]));
            pascalCaseBuilder.Append(word[1..]);
        }

        return pascalCaseBuilder.ToString();
    }

    private async Task AnalyzeEnums(OpenApiDocument document, List<OpenApiDiagnosticIssue> issues)
    {
        if (document.Components?.Schemas == null)
            return;

        foreach (KeyValuePair<string, IOpenApiSchema> schema in document.Components.Schemas)
        {
            await AnalyzeSchemaEnums(schema.Key, schema.Value, issues);
        }
    }

    private async Task AnalyzeSchemaEnums(string schemaName, IOpenApiSchema schema, List<OpenApiDiagnosticIssue> issues, string path = "")
    {
        if (schema == null) return;
        string currentPath = string.IsNullOrEmpty(path) ? schemaName : $"{path}.{schemaName}";
        if (schema.Enum != null && schema.Enum.Any())
        {
            if (schema.Enum.Any(e => e is IList<object> list && list.Count == 0))
            {
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Schema,
                    Code = "EMPTY_ENUM_ARRAY",
                    Message = $"Schema '{currentPath}' contains an empty enum array value",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
            if (schema.Enum.Count == 1)
            {
                JsonNode? value = schema.Enum.First();
                string? valueType = value?.GetType().Name ?? "null";
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Category = DiagnosticCategory.Schema,
                    Code = "SINGLE_VALUE_ENUM",
                    Message = $"Schema '{currentPath}' has an enum with only one value ({valueType}: {value})",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
            if (schema.Enum.OfType<JsonValue>().All(value => value.TryGetValue(out bool _)))
            {
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Warning,
                    Category = DiagnosticCategory.Schema,
                    Code = "BOOLEAN_ENUM",
                    Message = $"Schema '{currentPath}' uses an enum for boolean values - consider using type: boolean instead",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
            if (schema.Enum.Any(e => e is IList<object>))
            {
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Schema,
                    Code = "NESTED_ARRAY_ENUM",
                    Message = $"Schema '{currentPath}' contains nested arrays in enum values",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
            List<string> types = schema.Enum.Select(e => e?.GetType().Name ?? "null").Distinct().ToList();
            if (types.Count > 1)
            {
                issues.Add(new OpenApiDiagnosticIssue
                {
                    Severity = DiagnosticSeverity.Error,
                    Category = DiagnosticCategory.Schema,
                    Code = "MIXED_TYPE_ENUM",
                    Message = $"Schema '{currentPath}' has enum values of mixed types: {string.Join(", ", types)}",
                    Location = $"components.schemas.{currentPath}.enum",
                    ComponentName = schemaName,
                    ComponentType = "schema"
                });
            }
        }
        if (schema.Properties != null)
        {
            foreach (KeyValuePair<string, IOpenApiSchema> property in schema.Properties)
            {
                await AnalyzeSchemaEnums(property.Key, property.Value, issues, currentPath);
            }
        }
        if (schema.Items != null)
        {
            await AnalyzeSchemaEnums("items", schema.Items, issues, currentPath);
        }
        if (schema.AllOf != null)
        {
            for (int i = 0; i < schema.AllOf.Count; i++)
            {
                await AnalyzeSchemaEnums($"allOf[{i}]", schema.AllOf[i], issues, currentPath);
            }
        }
        if (schema.OneOf != null)
        {
            for (int i = 0; i < schema.OneOf.Count; i++)
            {
                await AnalyzeSchemaEnums($"oneOf[{i}]", schema.OneOf[i], issues, currentPath);
            }
        }
        if (schema.AnyOf != null)
        {
            for (int i = 0; i < schema.AnyOf.Count; i++)
            {
                await AnalyzeSchemaEnums($"anyOf[{i}]", schema.AnyOf[i], issues, currentPath);
            }
        }
    }
}
