using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;

namespace M57.Core.Scripts;

internal static class FigKeyWorkbook
{
    private static readonly char[] ResourceSeparators = [',', ';', '，', '；', '、', '\r', '\n'];

    private static readonly Dictionary<string, string> SequenceInfoKeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sequenceid"] = "sequenceId",
        ["序列id"] = "sequenceId",
        ["name"] = "name",
        ["名称"] = "name",
        ["version"] = "version",
        ["版本"] = "version",
        ["productmodel"] = "productModel",
        ["产品型号"] = "productModel",
        ["testkind"] = "testKind",
        ["测试类型"] = "testKind",
        ["description"] = "description",
        ["说明"] = "description",
        ["fixturehardwareid"] = "fixtureHardwareId",
        ["治具硬件id"] = "fixtureHardwareId",
        ["schemaversion"] = "schemaVersion",
        ["programresources"] = "resources",
        ["resources"] = "resources",
        ["资源声明"] = "resources",
    };

    private static readonly Dictionary<string, string> PhaseMap = new(StringComparer.OrdinalIgnoreCase)
    {
        [""] = "steps",
        ["main"] = "steps",
        ["主测试"] = "steps",
        ["setup"] = "setupSteps",
        ["初始化"] = "setupSteps",
        ["onfailure"] = "onFailureSteps",
        ["失败处理"] = "onFailureSteps",
        ["cleanup"] = "cleanupSteps",
        ["收尾"] = "cleanupSteps",
        ["sleepsetup"] = "sleepSetupSteps",
        ["休眠准备"] = "sleepSetupSteps",
        ["sleep"] = "sleepSteps",
        ["sleeptest"] = "sleepSteps",
        ["休眠测试"] = "sleepSteps",
    };

    private sealed class StepEntry
    {
        public required string Id { get; init; }
        public required string PhaseProperty { get; init; }
        public required bool HasOrder { get; init; }
        public required double Order { get; init; }
        public required int RowNumber { get; init; }
        public required JsonObject Node { get; init; }
    }

    public static JsonObject? TryRead(XLWorkbook workbook)
    {
        if (workbook is null)
        {
            throw new ArgumentNullException(nameof(workbook));
        }

        var sequenceInfoSheet = FindWorksheet(workbook, "Sequence Info", "SequenceInfo", "序列信息");
        var stepsSheet = FindWorksheet(workbook, "Steps", "步骤");

        if (sequenceInfoSheet is null || stepsSheet is null)
        {
            return null;
        }

        var root = new JsonObject();

        ReadSequenceInfo(sequenceInfoSheet, root);
        var stepById = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        ReadSteps(stepsSheet, root, stepById);

        var parametersSheet = FindWorksheet(workbook, "Parameters", "参数");
        if (parametersSheet is not null)
        {
            ReadParameters(parametersSheet, stepById);
        }

        var outputMappingsSheet = FindWorksheet(workbook, "Output Mappings", "OutputMappings", "输出映射");
        if (outputMappingsSheet is not null)
        {
            ReadOutputMappings(outputMappingsSheet, stepById);
        }

        var variablesSheet = FindWorksheet(workbook, "Variables", "变量");
        if (variablesSheet is not null)
        {
            ReadVariables(variablesSheet, root);
        }

        return root;
    }

    private static IXLWorksheet? FindWorksheet(XLWorkbook workbook, params string[] names)
    {
        foreach (var ws in workbook.Worksheets)
        {
            var trimmed = ws.Name.Trim();
            foreach (var candidate in names)
            {
                if (string.Equals(trimmed, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return ws;
                }
            }
        }

        return null;
    }

    private static void ReadSequenceInfo(IXLWorksheet sheet, JsonObject root)
    {
        var rows = GetNonEmptyRows(sheet);
        if (rows.Count <= 1)
        {
            return;
        }

        var headerMap = BuildHeaderMap(rows[0]);
        var keyCol = FindColumn(headerMap, "key", "field", "property", "name", "键", "字段", "属性", "名称", "项目");
        var valueCol = FindColumn(headerMap, "value", "content", "值", "内容");

        if (keyCol == 0 || valueCol == 0)
        {
            var headerCols = rows[0].CellsUsed()
                .Where(c => !string.IsNullOrWhiteSpace(GetCellText(c)))
                .Select(c => c.Address.ColumnNumber)
                .OrderBy(n => n)
                .ToList();

            if (headerCols.Count < 2)
            {
                return;
            }

            keyCol = headerCols[0];
            valueCol = headerCols[1];
        }

        foreach (var row in rows.Skip(1))
        {
            var rowNumber = row.RowNumber();
            var rawKey = GetCellText(row.Cell(keyCol));
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            var normalizedKey = NormalizeHeader(rawKey);
            if (!SequenceInfoKeyMap.TryGetValue(normalizedKey, out var jsonProperty))
            {
                continue;
            }

            var rawValue = GetCellText(row.Cell(valueCol));
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            if (string.Equals(jsonProperty, "resources", StringComparison.Ordinal))
            {
                root[jsonProperty] = ParseJsonArray(rawValue, sheet.Name, rowNumber);
            }
            else
            {
                root[jsonProperty] = rawValue;
            }
        }
    }

    private static void ReadSteps(
        IXLWorksheet sheet,
        JsonObject root,
        Dictionary<string, JsonObject> stepById)
    {
        var rows = GetNonEmptyRows(sheet);
        if (rows.Count <= 1)
        {
            root["steps"] = new JsonArray();
            return;
        }

        var headerMap = BuildHeaderMap(rows[0]);

        var orderCol = FindColumn(headerMap, "order", "序号");
        var phaseCol = FindColumn(headerMap, "phase", "阶段");
        var idCol = FindColumn(headerMap, "id");
        var nameCol = FindColumn(headerMap, "name", "名称");
        var stepTypeCol = FindColumn(headerMap, "steptype", "步骤类型", "类型");
        if (stepTypeCol == 0)
            throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rows[0].RowNumber()} is missing column Step Type.");
        var enabledCol = FindColumn(headerMap, "enabled", "启用");
        var timeoutMsCol = FindColumn(headerMap, "timeoutms", "超时ms");
        var retryCountCol = FindColumn(headerMap, "retrycount", "重试次数");
        var retryDelayMsCol = FindColumn(headerMap, "retrydelayms", "重试间隔ms");
        var onFailureActionCol = FindColumn(headerMap, "onfailureaction", "失败策略");
        var onErrorActionCol = FindColumn(headerMap, "onerroraction", "错误策略");
        var conditionCol = FindColumn(headerMap, "conditionexpression", "前置条件表达式");
        var breakpointCol = FindColumn(headerMap, "breakpoint", "断点");
        var skipCol = FindColumn(headerMap, "skip", "跳过");
        var allowParallelCol = FindColumn(headerMap, "allowparallel", "允许并行");
        var requiredResourcesCol = FindColumn(headerMap, "requiredresources", "所需资源");
        var descriptionCol = FindColumn(headerMap, "description", "说明");
        var childrenCol = FindColumn(headerMap, "children", "子步骤");
        var resourceWaitTimeoutCol = FindColumn(headerMap, "resourcewaittimeoutms", "资源等待超时ms");
        var resourcePriorityCol = FindColumn(headerMap, "resourcepriority", "资源优先级");
        var isRecoverableCol = FindColumn(headerMap, "isrecoverable", "可续跑");
        var recoveryPolicyCol = FindColumn(headerMap, "recoverypolicy", "恢复策略");
        var recoveryEntryStepIdCol = FindColumn(headerMap, "recoveryentrystepid", "恢复入口步骤id");
        var parametersCol = FindColumn(headerMap, "parameters", "参数");
        var outputMappingsCol = FindColumn(headerMap, "outputmappings", "输出映射");

        var entries = new List<StepEntry>();

        foreach (var row in rows.Skip(1))
        {
            var rowNumber = row.RowNumber();

            var rawPhase = ReadOptionalText(row, phaseCol);
            var normalizedPhase = NormalizeToken(rawPhase);
            if (!PhaseMap.TryGetValue(normalizedPhase, out var phaseProperty))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} has unknown phase '{rawPhase}'.");
            }

            var hasOrder = false;
            var orderValue = 0d;
            var rawOrder = ReadOptionalText(row, orderCol);
            if (!string.IsNullOrWhiteSpace(rawOrder))
            {
                if (!double.TryParse(rawOrder, NumberStyles.Float, CultureInfo.InvariantCulture, out orderValue) ||
                    double.IsNaN(orderValue) ||
                    double.IsInfinity(orderValue))
                {
                    throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Order '{rawOrder}' is not a valid number.");
                }

                hasOrder = true;
            }

            var rawId = ReadOptionalText(row, idCol);
            var stepId = string.IsNullOrWhiteSpace(rawId) ? $"step_{rowNumber}" : rawId;
            if (stepById.ContainsKey(stepId))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} has duplicate Step Id '{stepId}'.");
            }

            var stepObj = new JsonObject
            {
                ["id"] = stepId,
            };

            SetOptionalString(stepObj, "name", ReadOptionalText(row, nameCol));
            SetOptionalString(stepObj, "stepType", ReadOptionalText(row, stepTypeCol));
            SetOptionalBoolean(stepObj, "enabled", ReadOptionalText(row, enabledCol), sheet.Name, rowNumber);
            SetOptionalInt64(stepObj, "timeoutMs", ReadOptionalText(row, timeoutMsCol), sheet.Name, rowNumber);
            SetOptionalInt32(stepObj, "retryCount", ReadOptionalText(row, retryCountCol), sheet.Name, rowNumber);
            SetOptionalInt64(stepObj, "retryDelayMs", ReadOptionalText(row, retryDelayMsCol), sheet.Name, rowNumber);
            SetOptionalString(stepObj, "onFailureAction", ReadOptionalText(row, onFailureActionCol));
            SetOptionalString(stepObj, "onErrorAction", ReadOptionalText(row, onErrorActionCol));
            SetOptionalString(stepObj, "conditionExpression", ReadOptionalText(row, conditionCol));
            SetOptionalBoolean(stepObj, "breakpointEnabled", ReadOptionalText(row, breakpointCol), sheet.Name, rowNumber);
            SetOptionalBoolean(stepObj, "skip", ReadOptionalText(row, skipCol), sheet.Name, rowNumber);
            SetOptionalBoolean(stepObj, "allowParallel", ReadOptionalText(row, allowParallelCol), sheet.Name, rowNumber);

            var rawResources = ReadOptionalText(row, requiredResourcesCol);
            if (!string.IsNullOrWhiteSpace(rawResources))
            {
                var resourcesArray = new JsonArray();
                foreach (var item in rawResources.Split(ResourceSeparators, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmedItem = item.Trim();
                    if (trimmedItem.Length > 0)
                    {
                        resourcesArray.Add(trimmedItem);
                    }
                }

                stepObj["requiredResources"] = resourcesArray;
            }

            SetOptionalString(stepObj, "description", ReadOptionalText(row, descriptionCol));

            var rawChildren = ReadOptionalText(row, childrenCol);
            if (!string.IsNullOrWhiteSpace(rawChildren))
            {
                stepObj["children"] = ParseJsonArray(rawChildren, sheet.Name, rowNumber);
            }

            SetOptionalInt64(stepObj, "resourceWaitTimeoutMs", ReadOptionalText(row, resourceWaitTimeoutCol), sheet.Name, rowNumber);
            SetOptionalInt32(stepObj, "resourcePriority", ReadOptionalText(row, resourcePriorityCol), sheet.Name, rowNumber);
            SetOptionalBoolean(stepObj, "isRecoverable", ReadOptionalText(row, isRecoverableCol), sheet.Name, rowNumber);
            SetOptionalString(stepObj, "recoveryPolicy", ReadOptionalText(row, recoveryPolicyCol));
            SetOptionalString(stepObj, "recoveryEntryStepId", ReadOptionalText(row, recoveryEntryStepIdCol));

            var rawParameters = ReadOptionalText(row, parametersCol);
            if (!string.IsNullOrWhiteSpace(rawParameters))
            {
                stepObj["parameters"] = ParseJsonObject(rawParameters, sheet.Name, rowNumber);
            }

            var rawOutputMappings = ReadOptionalText(row, outputMappingsCol);
            if (!string.IsNullOrWhiteSpace(rawOutputMappings))
            {
                stepObj["outputMappings"] = ParseJsonObject(rawOutputMappings, sheet.Name, rowNumber);
            }

            stepById.Add(stepId, stepObj);
            entries.Add(new StepEntry
            {
                Id = stepId,
                PhaseProperty = phaseProperty,
                HasOrder = hasOrder,
                Order = orderValue,
                RowNumber = rowNumber,
                Node = stepObj,
            });
        }

        var phaseArrays = new Dictionary<string, JsonArray>(StringComparer.Ordinal)
        {
            ["steps"] = new JsonArray(),
        };

        foreach (var entry in entries
            .OrderBy(e => e.HasOrder ? 0 : 1)
            .ThenBy(e => e.Order)
            .ThenBy(e => e.RowNumber))
        {
            if (!phaseArrays.TryGetValue(entry.PhaseProperty, out var array))
            {
                array = new JsonArray();
                phaseArrays[entry.PhaseProperty] = array;
            }

            array.Add(entry.Node);
        }

        foreach (var kvp in phaseArrays)
        {
            root[kvp.Key] = kvp.Value;
        }
    }

    private static void ReadParameters(IXLWorksheet sheet, Dictionary<string, JsonObject> stepById)
    {
        var rows = GetNonEmptyRows(sheet);
        if (rows.Count <= 1)
        {
            return;
        }

        var headerMap = BuildHeaderMap(rows[0]);
        var stepIdCol = FindColumn(headerMap, "stepid", "步骤id");
        var keyCol = FindColumn(headerMap, "key", "参数键");
        var valueCol = FindColumn(headerMap, "value", "值");
        var typeCol = FindColumn(headerMap, "type", "类型");

        if (stepIdCol == 0 || keyCol == 0 || valueCol == 0)
        {
            throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rows[0].RowNumber()} is missing required columns (Step Id / Key / Value).");
        }

        foreach (var row in rows.Skip(1))
        {
            var rowNumber = row.RowNumber();
            var stepId = ReadOptionalText(row, stepIdCol);
            if (string.IsNullOrWhiteSpace(stepId))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Step Id cannot be empty.");
            }

            if (!stepById.TryGetValue(stepId, out var stepObj))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} references unknown Step Id '{stepId}'.");
            }

            var key = ReadOptionalText(row, keyCol);
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Key cannot be empty.");
            }

            var rawValue = ReadOptionalText(row, valueCol);
            var rawType = ReadOptionalText(row, typeCol);
            var parsedValue = ParseTypedValue(rawValue, rawType, sheet.Name, rowNumber);

            if (stepObj["parameters"] is not JsonObject parametersObj)
            {
                parametersObj = new JsonObject();
                stepObj["parameters"] = parametersObj;
            }

            SetNestedParameter(parametersObj, key, parsedValue, sheet.Name, rowNumber);
        }
    }

    private static void ReadOutputMappings(IXLWorksheet sheet, Dictionary<string, JsonObject> stepById)
    {
        var rows = GetNonEmptyRows(sheet);
        if (rows.Count <= 1)
        {
            return;
        }

        var headerMap = BuildHeaderMap(rows[0]);
        var stepIdCol = FindColumn(headerMap, "stepid", "步骤id");
        var outputKeyCol = FindColumn(headerMap, "outputkey", "输出键");
        var variableCol = FindColumn(headerMap, "variable", "写入变量");

        if (stepIdCol == 0 || outputKeyCol == 0 || variableCol == 0)
        {
            throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rows[0].RowNumber()} is missing required columns (Step Id / Output Key / Variable).");
        }

        foreach (var row in rows.Skip(1))
        {
            var rowNumber = row.RowNumber();
            var stepId = ReadOptionalText(row, stepIdCol);
            if (string.IsNullOrWhiteSpace(stepId))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Step Id cannot be empty.");
            }

            if (!stepById.TryGetValue(stepId, out var stepObj))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} references unknown Step Id '{stepId}'.");
            }

            var outputKey = ReadOptionalText(row, outputKeyCol);
            if (string.IsNullOrWhiteSpace(outputKey))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Output Key cannot be empty.");
            }

            var variable = ReadOptionalText(row, variableCol);
            if (string.IsNullOrWhiteSpace(variable))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Variable cannot be empty.");
            }

            if (stepObj["outputMappings"] is not JsonObject mappingsObj)
            {
                mappingsObj = new JsonObject();
                stepObj["outputMappings"] = mappingsObj;
            }

            mappingsObj[outputKey] = variable;
        }
    }

    private static void ReadVariables(IXLWorksheet sheet, JsonObject root)
    {
        var rows = GetNonEmptyRows(sheet);
        if (rows.Count <= 1)
        {
            return;
        }

        var headerMap = BuildHeaderMap(rows[0]);
        var nameCol = FindColumn(headerMap, "name", "变量名");
        var valueCol = FindColumn(headerMap, "value", "值");
        var typeCol = FindColumn(headerMap, "type", "类型");

        if (nameCol == 0 || valueCol == 0)
        {
            throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rows[0].RowNumber()} is missing required columns (Name / Value).");
        }

        var variablesObj = new JsonObject();
        foreach (var row in rows.Skip(1))
        {
            var rowNumber = row.RowNumber();
            var name = ReadOptionalText(row, nameCol);
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ScriptFormatException($"Worksheet '{sheet.Name}' row {rowNumber} Name cannot be empty.");
            }

            var rawValue = ReadOptionalText(row, valueCol);
            var rawType = ReadOptionalText(row, typeCol);
            variablesObj[name] = ParseTypedValue(rawValue, rawType, sheet.Name, rowNumber);
        }

        root["variables"] = variablesObj;
    }

    private static void SetNestedParameter(
        JsonObject rootObj,
        string key,
        JsonNode? value,
        string sheetName,
        int rowNumber)
    {
        var segments = key.Split('.');
        if (segments.Any(string.IsNullOrWhiteSpace))
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} parameter key '{key}' contains an empty segment.");
        }

        var current = rootObj;
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var seg = segments[i].Trim();
            if (current.TryGetPropertyValue(seg, out var existing))
            {
                if (existing is JsonObject childObj)
                {
                    current = childObj;
                }
                else
                {
                    throw new ScriptFormatException(
                        $"Worksheet '{sheetName}' row {rowNumber} parameter key '{key}' nesting conflict: '{seg}' already has a non-object value.");
                }
            }
            else
            {
                var nextObj = new JsonObject();
                current[seg] = nextObj;
                current = nextObj;
            }
        }

        var leafKey = segments[^1].Trim();
        if (current.TryGetPropertyValue(leafKey, out var existingLeaf) &&
            existingLeaf is JsonObject &&
            value is not JsonObject)
        {
            throw new ScriptFormatException(
                $"Worksheet '{sheetName}' row {rowNumber} parameter key '{key}' nesting conflict: '{leafKey}' already has child objects.");
        }

        current[leafKey] = value;
    }

    private static JsonNode? ParseTypedValue(string rawValue, string rawType, string sheetName, int rowNumber)
    {
        var typeName = string.IsNullOrWhiteSpace(rawType) ? "string" : rawType.Trim().ToLowerInvariant();

        if (typeName is not ("string" or "number" or "boolean" or "array" or "object" or "null"))
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} has unsupported type '{rawType}'.");
        }

        if (typeName == "null")
        {
            return null;
        }

        if (typeName == "string")
        {
            return JsonValue.Create(rawValue);
        }

        if (IsVariableReference(rawValue))
        {
            return JsonValue.Create(rawValue);
        }

        return typeName switch
        {
            "number" => ParseNumber(rawValue, sheetName, rowNumber),
            "boolean" => JsonValue.Create(ParseBoolean(rawValue, sheetName, rowNumber)),
            "array" => ParseJsonArray(rawValue, sheetName, rowNumber),
            "object" => ParseJsonObject(rawValue, sheetName, rowNumber),
            _ => throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} has unsupported type '{rawType}'."),
        };
    }

    private static bool IsVariableReference(string value)
    {
        var trimmed = value.Trim();
        return (trimmed.StartsWith("${", StringComparison.Ordinal) && trimmed.EndsWith("}", StringComparison.Ordinal))
            || (trimmed.StartsWith("{{", StringComparison.Ordinal) && trimmed.EndsWith("}}", StringComparison.Ordinal));
    }

    private static JsonValue ParseNumber(string rawValue, string sheetName, int rowNumber)
    {
        if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longVal))
        {
            return JsonValue.Create(longVal);
        }

        if (decimal.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var decVal))
        {
            return JsonValue.Create(decVal);
        }

        if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal) &&
            !double.IsNaN(dblVal) &&
            !double.IsInfinity(dblVal))
        {
            return JsonValue.Create(dblVal);
        }

        throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} number '{rawValue}' is invalid.");
    }

    private static bool ParseBoolean(string rawValue, string sheetName, int rowNumber)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("1", StringComparison.Ordinal) ||
            trimmed.Equals("是", StringComparison.Ordinal))
        {
            return true;
        }

        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("0", StringComparison.Ordinal) ||
            trimmed.Equals("否", StringComparison.Ordinal))
        {
            return false;
        }

        throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} boolean '{rawValue}' is invalid.");
    }

    private static JsonArray ParseJsonArray(string rawValue, string sheetName, int rowNumber)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawValue);
        }
        catch (JsonException ex)
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} JSON array is invalid: {ex.Message}");
        }

        if (node is not JsonArray array)
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} expects a JSON array.");
        }

        return array;
    }

    private static JsonObject ParseJsonObject(string rawValue, string sheetName, int rowNumber)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(rawValue);
        }
        catch (JsonException ex)
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} JSON object is invalid: {ex.Message}");
        }

        if (node is not JsonObject obj)
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} expects a JSON object.");
        }

        return obj;
    }

    private static void SetOptionalString(JsonObject obj, string key, string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            obj[key] = value;
        }
    }

    private static void SetOptionalBoolean(JsonObject obj, string key, string rawValue, string sheetName, int rowNumber)
    {
        if (!string.IsNullOrWhiteSpace(rawValue))
        {
            obj[key] = ParseBoolean(rawValue, sheetName, rowNumber);
        }
    }

    private static void SetOptionalInt32(JsonObject obj, string key, string rawValue, string sheetName, int rowNumber)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        if (!int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} integer '{rawValue}' is invalid.");
        }

        obj[key] = val;
    }

    private static void SetOptionalInt64(JsonObject obj, string key, string rawValue, string sheetName, int rowNumber)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return;
        }

        if (!long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
        {
            throw new ScriptFormatException($"Worksheet '{sheetName}' row {rowNumber} integer '{rawValue}' is invalid.");
        }

        obj[key] = val;
    }

    private static List<IXLRow> GetNonEmptyRows(IXLWorksheet sheet)
    {
        return sheet.RowsUsed()
            .Where(r => !IsRowEmpty(r))
            .ToList();
    }

    private static bool IsRowEmpty(IXLRow row)
    {
        foreach (var cell in row.CellsUsed())
        {
            if (!string.IsNullOrWhiteSpace(GetCellText(cell)))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, int> BuildHeaderMap(IXLRow headerRow)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var cell in headerRow.CellsUsed())
        {
            var text = GetCellText(cell);
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var normalized = NormalizeHeader(text);
            if (normalized.Length > 0 && !map.ContainsKey(normalized))
            {
                map[normalized] = cell.Address.ColumnNumber;
            }
        }

        return map;
    }

    private static int FindColumn(Dictionary<string, int> headerMap, params string[] normalizedNames)
    {
        foreach (var name in normalizedNames)
        {
            if (headerMap.TryGetValue(name, out var col))
            {
                return col;
            }
        }

        return 0;
    }

    private static string ReadOptionalText(IXLRow row, int col)
    {
        return col > 0 ? GetCellText(row.Cell(col)) : string.Empty;
    }

    private static string GetCellText(IXLCell cell)
    {
        if (cell.IsEmpty())
        {
            return string.Empty;
        }

        return cell.Value.ToString(CultureInfo.InvariantCulture).Trim();
    }

    private static string NormalizeHeader(string header)
    {
        var cleaned = header
            .Replace("(JSON)", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("（JSON）", string.Empty, StringComparison.OrdinalIgnoreCase);
        return NormalizeToken(cleaned);
    }

    private static string NormalizeToken(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return string.Concat(text.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
    }
}
