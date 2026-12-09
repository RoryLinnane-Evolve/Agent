# Ragent Engineering Design Document

| Item | Value |
|---|---|
| Subject | Internal design of the Ragent agent framework |
| Packages | `Ragent` (core), `Ragent.Tools` (built-in tools) |
| Target framework | .NET 10 (`net10.0`) |
| Source revision | `65a1f0d` (branch `main`) |
| Date | 2026-11-10 |
| Language standard | ASD-STE100 Simplified Technical English |

---

## 1. Introduction

### 1.1 Purpose

This document tells how the Ragent framework operates internally.
It gives the data flow, the algorithms, the contracts between components, and the known limits.
Use this document when you change the framework, add an LLM backend, or find the cause of a fault.

### 1.2 Scope

This document covers these items:

- The `Agent` class and its message loop.
- Tool discovery by reflection.
- The workflow plan format, its validation, and its execution.
- The LLM client layer.
- The configuration object, `AgentConfig`.
- The error model and the concurrency model.

This document does not cover the sample applications in `sample/`.
It refers to them only to show how a host uses the framework.

### 1.3 Audience

The reader is a .NET engineer. The reader knows C#, `async`/`await`, and reflection.
The reader does not need to know the Ragent source code before reading.

### 1.4 Language

This document uses ASD-STE100 Simplified Technical English (STE).
Thus, sentences are short, the voice is active, and each word has one meaning.
Code identifiers (for example, `ProcessMessage`) are technical names. STE permits them.

### 1.5 Terms

| Term | Meaning in this document |
|---|---|
| Agent | One instance of the `Ragent.Agent.Agent` class. |
| Host | The application that creates and uses an agent. |
| LLM | Large language model. The remote or local model that makes the text responses. |
| LLM client | An object that implements `ILLMClient`. It sends text to one LLM and returns the reply. |
| Tool | A `public static` method with the `[Tool]` attribute, in a class with the `[ToolCollection]` attribute. |
| Tool ID | The unique string in `[Tool(Id = ...)]`. The LLM uses this string to identify a tool. |
| Plan | A JSON object from the LLM that contains a list of steps. Also called a workflow plan. |
| Step | One tool call in a plan. A step has a step ID, a tool ID, and parameters. |
| Placeholder | The text `{{stepId}}` in a parameter value. It refers to the output of a different step. |
| Dependency | Step B has a dependency on step A when a parameter of B contains `{{A}}`. |
| Wave | A set of steps that have no dependency on each other. The executor runs one wave at a time. |
| Iteration | One cycle of "send prompt to LLM, then parse, validate, and execute a plan". |
| Chat history | The list of `Message` values that the agent keeps for the host. |
| Conversation history | The list of turns that an LLM client keeps and sends to the LLM. |

---

## 2. System overview

### 2.1 Function

Ragent connects an LLM to .NET methods.
The host gives a user message to the agent.
The LLM then replies in one of two forms:

1. **Plain text.** The agent records the text as the answer.
2. **A JSON plan.** The agent validates the plan and runs the tools in the plan.
   The agent then sends the tool results to the LLM. The LLM can reply with a new plan or with plain text.

The LLM does not call tools directly.
The LLM only writes a plan. The agent executes the plan deterministically.
This design does not use the native "function calling" feature of any LLM provider.
Thus, all backends use the same text protocol.

### 2.2 Design principles

- **Provider independence.** The core loop depends only on `Task<string> Send(string)`.
- **Zero registration code.** Attributes identify tools. The agent finds them by reflection.
- **Plan first, then execute.** The LLM sends all calls for one iteration in one response.
  The agent runs independent calls in parallel.
- **Data dependencies, not list order.** Placeholders define the execution order.
- **Fail soft.** Tool faults and LLM faults become messages in the chat history.
  `ProcessMessage` does not throw for these faults.

### 2.3 Package structure

```mermaid
flowchart LR
    subgraph Host["Host application"]
        H[Program / web API]
        HT["Host tools<br/>[ToolCollection]"]
    end
    subgraph Core["Ragent (NuGet)"]
        A[Agent]
        C[AgentConfig]
        P[Planning<br/>PlanParser / WorkflowExecutor / OutputReference]
        R[Reflection attributes<br/>Tool / ToolCollection / ToolParam]
        L[ILLMClient + 4 clients]
        PR[(tool_picker_prompt.md<br/>embedded resource)]
    end
    subgraph Tools["Ragent.Tools (NuGet)"]
        BT["Built-in tools<br/>[ToolCollection]"]
    end
    H --> A
    C --> A
    A --> P
    A --> L
    A -. reflection scan .-> HT
    A -. reflection scan .-> BT
    A --> PR
    L --> Ext[(LLM provider:<br/>Ollama / Gemini / OpenAI / Anthropic)]
```

### 2.4 Source map

| Component | File | Responsibility |
|---|---|---|
| `Agent` | `src/Ragent/Agent/Agent.cs` | Construction, tool discovery, message loop, tool invocation, retry. |
| `EAgentStatus` | `src/Ragent/Agent/EAgentStatus.cs` | Agent state values. |
| `Message`, `MessageExtensions` | `src/Ragent/Agent/Messages/Message.cs` | Chat history entry and its display format. |
| `EMessageType` | `src/Ragent/Agent/Messages/EMessageType.cs` | Message kinds. |
| `ParamPair` | `src/Ragent/Agent/Messages/ParamPair.cs` | One `name`/`value` parameter from the LLM. |
| `WorkflowPlan`, `WorkflowStep` | `src/Ragent/Agent/Planning/WorkflowPlan.cs` | Plan data model. |
| `PlanParser` | `src/Ragent/Agent/Planning/PlanParser.cs` | Converts an LLM response into a plan, or into "no plan". |
| `OutputReference` | `src/Ragent/Agent/Planning/OutputReference.cs` | Finds and replaces `{{stepId}}` placeholders. |
| `WorkflowExecutor` | `src/Ragent/Agent/Planning/WorkflowExecutor.cs` | Plan validation, wave scheduling, parallel execution. |
| `AgentConfig` | `src/Ragent/Config/Config.cs` | All configuration values. |
| `ILLMClient` | `src/Ragent/LLMClients/ILLMClient.cs` | LLM backend contract. |
| `EModel` | `src/Ragent/LLMClients/EModel.cs` | Built-in model selection values. |
| LLM clients | `src/Ragent/LLMClients/{Ollama,Gemini,OpenAI,Anthropic}/` | One backend each. |
| Attributes | `src/Ragent/Reflection/` | `Tool`, `ToolCollection`, `ToolParam`, and `ToolInfo`. |
| System prompt | `src/Ragent/Prompts/tool_picker_prompt.md` | Default system prompt. The build embeds it in the assembly. |
| Built-in tools | `src/Ragent.Tools/` | Optional tool package. Marker type: `RagentTools`. |

---

## 3. Agent construction

### 3.1 Sequence

The constructor `Agent(ILogger<Agent> logger, AgentConfig config)` does these steps in this order:

1. It sets `Status` to `LOADING`.
2. It loads the system prompt (section 3.2).
3. It discovers the tools (section 3.3).
4. It writes the tool list into the system prompt (section 3.4).
5. It creates the LLM client (section 3.5).
6. It sets `Status` to `IDLE`.

All of these steps are synchronous. The constructor does no network I/O.
But some LLM client constructors read environment variables. These constructors throw when a key is missing.

```mermaid
sequenceDiagram
    participant Host
    participant Agent
    participant Asm as Assemblies
    participant Factory as LLMClientFactory / CreateClient
    Host->>Agent: new Agent(logger, config)
    Agent->>Agent: Status = LOADING
    Agent->>Agent: LoadSystemPrompt(config)
    Agent->>Asm: GetTypes() for each scanned assembly
    Asm-->>Agent: types
    Agent->>Agent: Build AvailableTools + _toolMethods
    Agent->>Agent: Replace "{tools}" in prompt
    Agent->>Factory: create client(systemPrompt)
    Factory-->>Agent: ILLMClient
    Agent->>Agent: Status = IDLE
```

### 3.2 System prompt resolution

`LoadSystemPrompt` uses these rules:

| Condition | Result |
|---|---|
| `SystemPromptOverride` is not null | The agent uses the override text. It ignores `ExtraSystemInstructions`. |
| `SystemPromptOverride` is null | The agent reads the embedded resource whose name ends with `Prompts.tool_picker_prompt.md`. |
| The embedded resource is missing | The constructor throws `FileNotFoundException`. |
| `ExtraSystemInstructions` is not null (and no override) | The agent adds two newlines and the extra text to the end of the prompt. |

After this step, the agent replaces the text `{tools}` with the tool list (section 3.4).
This replacement also occurs on an override prompt.
If an override prompt does not contain `{tools}`, the LLM does not get the tool list.

### 3.3 Tool discovery

`GetAvailableTools` finds tools by reflection.

**Scanned assemblies.** The agent scans these assemblies. It removes null values and duplicates.

1. The Ragent core assembly (`typeof(Agent).Assembly`).
2. The entry assembly (`Assembly.GetEntryAssembly()`). This value can be null, for example in some test runners.
3. Each assembly in `AgentConfig.AdditionalAssemblies`.

**Selection rules.** A method becomes a tool only when all of these conditions are true:

- The declaring type has the `[ToolCollection]` attribute. The agent does not examine base classes.
- The method is `public` and `static`, and the type declares it directly (`BindingFlags.DeclaredOnly`).
- The method has the `[Tool]` attribute.
- The tool ID is not in `AgentConfig.ToolIdsBlackList`. The comparison is exact and case-sensitive.

**Type load faults.** When `Assembly.GetTypes()` throws `ReflectionTypeLoadException`, the agent logs a warning.
It then skips that full assembly. It does not use the partial type list from the exception.

**Output.** Discovery makes two collections:

| Collection | Type | Content |
|---|---|---|
| `AvailableTools` | `List<ToolInfo>` (public) | ID, name, description, return type, and parameters of each tool. Each parameter is a tuple: (name, `Type`, description or null). |
| `_toolMethods` | `Dictionary<string, MethodInfo>` (private) | Tool ID to `MethodInfo`. |

The agent does discovery one time, in the constructor.
Tools in assemblies that load after construction are not available.

### 3.4 Tool list format

The agent makes one text block for each tool and joins the blocks with a newline.
The format of one block is:

```text
<toolId>: <description>
	Params: <param1>: <description-or-type>
<param2>: <description-or-type>
```

For each parameter, the agent writes the `[ToolParam]` description.
If there is no `[ToolParam]`, the agent writes the CLR type name (for example, `String`).
The agent does not write both. Thus, the LLM does not see the parameter type when a description exists.
The agent does not send the tool `Name` or the return type to the LLM.

### 3.5 LLM client creation

The agent creates the client with this precedence:

1. If `AgentConfig.LLMClientFactory` is not null, the agent calls it with the final system prompt.
   The agent ignores `Model` in this case.
2. Otherwise, the agent calls `CreateClient(config.Model, systemPrompt)`.

`CreateClient` maps `EModel` values to clients:

| `EModel` | Client | Model string |
|---|---|---|
| `OLLAMA_MISTRAL` | `OllamaClient` | `mistral` |
| `OLLAMA_LLAMA32` | `OllamaClient` | `llama3.2` |
| `GEMINI_2_5_FLASH` | `GeminiClient` | `gemini-2.5-flash` |
| `OPENAI_GPT_4O` | `OpenAIClient` | `gpt-4o` |
| `OPENAI_GPT_4O_MINI` | `OpenAIClient` | `gpt-4o-mini` |
| `ANTHROPIC_CLAUDE_SONNET_4_5` | `AnthropicClient` | `claude-sonnet-4-5` |
| `ANTHROPIC_CLAUDE_HAIKU_4_5` | `AnthropicClient` | `claude-haiku-4-5` |
| Other value | `OllamaClient` | `mistral` |

The system prompt is fixed for the life of the client.
To change the prompt or the tool set, create a new agent.

---

## 4. Message processing

### 4.1 Entry point

`public async Task ProcessMessage(string message)` is the only entry point for a user turn.
The method does not return the answer. The host reads the answer from `ChatHistory`.
The host can also set `OnMessageReceived` to get a notification when the history changes.

### 4.2 Control flow

```mermaid
flowchart TD
    Start([ProcessMessage]) --> U[Append USER message<br/>Status = THINKING<br/>callback]
    U --> Loop{iteration &lt; max&#40;1, MaxIterations&#41;?}
    Loop -- yes --> Send[Send prompt to LLM]
    Send --> Parse{PlanParser.TryParse}
    Parse -- null --> Text[Append AGENT message<br/>Status = IDLE<br/>callback]
    Text --> End([Return])
    Parse -- plan --> Val{WorkflowExecutor.Validate}
    Val -- errors --> VErr[Append AGENT_ERROR<br/>callback<br/>prompt = correction request]
    VErr --> Loop
    Val -- valid --> PlanMsg[Append AGENT_PLAN<br/>callback]
    PlanMsg --> Exec[Status = WORKING<br/>WorkflowExecutor.ExecuteAsync]
    Exec --> Res[Append one message per step<br/>callback<br/>prompt = results summary]
    Res --> Loop
    Loop -- no --> Final[Send budget-exhausted prompt<br/>Append AGENT message<br/>Status = IDLE<br/>callback]
    Final --> End
    Send -. exception .-> Catch[Append AGENT_ERROR<br/>Status = IDLE<br/>callback]
    Catch --> End
```

### 4.3 Steps

1. The agent adds a `USER` message to the chat history.
2. The agent sets `Status` to `THINKING` and calls `OnMessageReceived`.
3. The agent sets the first prompt to the raw user message.
4. The agent starts the iteration loop. The limit is `Math.Max(1, MaxIterations)`.
   Thus, a value of 0 or less gives one iteration.
5. In each iteration, the agent does these steps:
   1. It sets `Status` to `THINKING` and sends the prompt to the LLM client.
   2. It gives the response to `PlanParser.TryParse` (section 5).
   3. If the result is null, the response is the final answer.
      The agent adds an `AGENT` message, sets `Status` to `IDLE`, calls the callback, and returns.
   4. If the result is a plan, the agent validates it (section 6).
   5. If validation fails, the agent adds an `AGENT_ERROR` message with the errors.
      The next prompt asks the LLM for a corrected plan. The loop continues.
      An invalid plan uses one iteration.
   6. If validation passes, the agent adds an `AGENT_PLAN` message. The content is `WorkflowPlan.Describe()`.
   7. The agent sets `Status` to `WORKING` and executes the plan (section 7).
   8. The agent adds one message for each step, in plan order.
   9. The next prompt contains the result of each step. It asks the LLM for a new plan or for a plain-text answer.
6. If the loop ends without a plain-text answer, the agent sends a final prompt.
   This prompt tells the LLM to give a plain-text answer only.
   The agent adds the reply as an `AGENT` message. It does not parse this reply as a plan.
7. The agent sets `Status` to `IDLE` and calls the callback.

### 4.4 Prompts that the agent sends

The LLM client adds each prompt to its conversation history as a `user` turn.
The agent sends these texts:

| Event | Prompt text |
|---|---|
| First iteration | The raw user message. |
| Plan is invalid | `Your plan was invalid and was not executed:\n<errors>\nProduce a corrected plan, or reply in plain text if no tools are needed.` |
| Plan executed | `The workflow plan finished with these step results:\n<results>\nIf further tool calls are needed to complete the user's request, reply with a new plan (JSON only). Otherwise reply in plain text with a brief answer for the user based on these results.` |
| Iteration budget used | `You have used your tool budget. Reply in plain text only with your best final answer for the user.` |

Each `<results>` line is `Message.PrettyString()` for one step.
An example line is `Tool Result: [s1] 42`.

### 4.5 Exception boundary

A `try`/`catch` block surrounds the full loop.
Any exception in the loop becomes an `AGENT_ERROR` message that contains `ex.Message`.
Examples are an HTTP fault in a client and an exception in `OnMessageReceived`.
The agent logs the exception, sets `Status` to `IDLE`, and calls the callback again.

The first `OnMessageReceived` call (step 2 in section 4.3) is outside the `try` block.
If that call throws, the exception goes to the host, and `Status` stays at `THINKING`.

---

## 5. Response parsing

`PlanParser.TryParse(string response)` decides if a response is a plan.
A null result means "plain text".

### 5.1 Algorithm

1. Remove a surrounding Markdown code fence (section 5.2).
2. Trim the text. If the text is empty or the first character is not `{`, return null.
3. Parse the text as a `JObject`. If the parse fails, return null.
4. If the object has a `plan` property that is a JSON array, deserialize it to `WorkflowPlan`.
   If deserialization fails, return null.
5. Else, if the object has a `toolId` property, use the legacy format.
   Make a plan with one step. The step ID is `s1`. The tool ID and parameters come from the object.
6. Else, return null.

### 5.2 Code fence removal

`StripCodeFences` removes a fence only when all of these conditions are true:

- The trimmed text starts with three backticks.
- The text contains a newline.
- The last three backticks occur after the first newline.

The method removes the first line (for example, ```` ```json ````) and all text from the last fence to the end.

### 5.3 Accepted formats

**Workflow plan (current format):**

```json
{ "plan": [
  { "stepId": "s1", "toolId": "scrape_url", "params": [ { "name": "url", "value": "https://example.com/a" } ] },
  { "stepId": "s2", "toolId": "summarise",  "params": [ { "name": "text", "value": "{{s1}}" } ] }
] }
```

**Legacy single call:**

```json
{ "toolId": "square_root", "params": [ { "name": "value", "value": "16" } ] }
```

### 5.4 Consequences

- A response with text before the JSON is plain text. The user sees the raw JSON.
- A JSON object with neither `plan` nor `toolId` is plain text.
- A malformed plan does not cause an error message. The agent shows it to the user as text.
- All parameter values are strings (`ParamPair.Value` is `string`).
  A JSON number in `value` becomes its string form during deserialization.

---

## 6. Plan model and validation

### 6.1 Data model

```mermaid
classDiagram
    class WorkflowPlan {
        +List~WorkflowStep~ Steps  «json: plan»
        +Describe() string
    }
    class WorkflowStep {
        +string StepId  «json: stepId»
        +string ToolId  «json: toolId»
        +List~ParamPair~ Params  «json: params»
        +IReadOnlyList~string~ Dependencies  «computed»
    }
    class ParamPair {
        +string Name  «json: name»
        +string Value  «json: value»
    }
    WorkflowPlan "1" *-- "many" WorkflowStep
    WorkflowStep "1" *-- "many" ParamPair
```

`WorkflowStep.Dependencies` is not stored. Each read calculates it again from the parameter values.
The value is the distinct list of step IDs in all placeholders of the step.

### 6.2 Placeholder syntax

`OutputReference` uses this regular expression:

```regex
\{\{\s*([A-Za-z0-9_\-.]+)\s*\}\}
```

- Spaces inside the braces are permitted: `{{ s1 }}` is equal to `{{s1}}`.
- A step ID in a placeholder can contain letters, digits, `_`, `-`, and `.` only.
  A step ID with other characters cannot be the target of a placeholder.
- `Substitute` replaces each placeholder that has a known output. It does not change unknown placeholders.
- Substitution occurs one time. If a tool output contains `{{x}}`, the agent does not expand it again.
- A placeholder can be part of a longer value, for example `"Summary of {{s1}} and {{s2}}"`.

### 6.3 Validation rules

`WorkflowExecutor.Validate(plan, knownToolIds)` runs before execution. It returns a list of error texts.
An empty list means the plan is valid.

| # | Rule | Error text |
|---|---|---|
| V1 | The plan has one or more steps. | `Plan contains no steps.` (Validation stops here.) |
| V2 | Step IDs are unique. | `Duplicate step ID '<id>'.` |
| V3 | Each step has a step ID that is not blank. | `A step is missing its stepId.` |
| V4 | Each step has a tool ID that is not blank. | `Step '<id>' is missing its toolId.` |
| V5 | Each tool ID is a discovered tool that is not on the blacklist. | `Step '<id>' references unknown tool '<tool>'.` |
| V6 | A step does not refer to its own output. | `Step '<id>' references its own output.` |
| V7 | Each placeholder refers to a step in the plan. | `Step '<id>' references unknown step '<dep>'.` |
| V8 | The dependency graph has no cycle. The agent checks this rule only when V1–V7 pass. | `Plan contains a dependency cycle involving: <ids>.` |

Validation does not examine parameter names or parameter types.
The agent finds those faults during invocation (section 8).

`ExecuteAsync` also does a smaller structural check (`ValidateStructure`: rules V1 and V2).
This check protects callers that use `WorkflowExecutor` without `Validate`.

---

## 7. Plan execution

### 7.1 Wave scheduling

`WorkflowExecutor.ComputeWaves` puts the steps into waves. It uses a level-by-level form of Kahn's algorithm:

1. Set `pending` to all steps. Set `scheduled` to an empty set.
2. Find each pending step whose in-plan dependencies are all in `scheduled`.
   The algorithm ignores references to step IDs that are not in the plan.
3. If no step is ready, stop. The steps that stay in `pending` are part of a cycle.
4. Put the ready steps into a new wave. Move them from `pending` to `scheduled`.
5. Go back to step 2.

The order of steps in a wave is the order in the plan.

### 7.2 Execution

`ExecuteAsync` processes the waves in sequence.
In each wave, it starts all steps and waits for all of them (`Task.WhenAll`).
A `SemaphoreSlim` with `MaxParallelTools` slots limits the number of tools that run at the same time.
A value less than 1 becomes 1.

A wave is a barrier. A step in wave *n* + 1 starts only after all steps in wave *n* are complete.
This is true also when the dependencies of the step finished earlier.
This design is simple and deterministic. Its cost is some idle time when the durations of tools are very different.

For each step, `ExecuteStep` does these steps:

1. It waits for a semaphore slot.
2. If a dependency of the step failed, the step does not run.
   The step result is `TOOL_ERROR` with the text `[<id>] Skipped: dependency step(s) failed: <ids>.`
   The step is then also a failed step.
3. It replaces the placeholders in each parameter value with the outputs of earlier steps.
4. It calls the invoke callback (`Agent.InvokeToolWithRetryAsync`) with the tool ID and the resolved parameters.
5. If the result type is `TOOL_RESULT`, the agent records the content as the output of the step.
   For all other result types, the step is a failed step.
6. It records the result. It adds the prefix `[<stepId>] ` to the content.
7. It releases the semaphore slot.

Steps without a dependency on a failed step continue to run.
After all waves, each step that is part of a cycle gets an `AGENT_ERROR` result.
(Validation usually stops these plans before execution.)

`ExecuteAsync` returns one message for each step, **in plan order**, not in completion order.

### 7.3 Worked example

Plan:

| Step | Tool | Parameter values | Dependencies |
|---|---|---|---|
| s1 | `scrape_url` | `url=https://a` | — |
| s2 | `scrape_url` | `url=https://b` | — |
| s3 | `summarise` | `text={{s1}}\n{{s2}}` | s1, s2 |
| s4 | `word_count` | `text={{s1}}` | s1 |

Schedule:

```mermaid
gantt
    dateFormat X
    axisFormat %s
    section Wave 1
    s1 scrape_url :0, 3
    s2 scrape_url :0, 5
    section Wave 2
    s3 summarise  :5, 7
    s4 word_count :5, 6
```

- Wave 1 has s1 and s2. They run in parallel.
- Wave 2 has s3 and s4. Both start after s2 is complete, because wave 1 is a barrier.
- If s2 fails, s3 does not run (it gets a "Skipped" `TOOL_ERROR`). s4 runs, because it needs only s1.
- The returned list is in the order s1, s2, s3, s4.

---

## 8. Tool invocation

### 8.1 Parameter binding

`Agent.InvokeToolAsync(toolId, parameters)` binds the parameters with these rules:

1. It finds the `ToolInfo` with the tool ID. If it does not find one, it returns `AGENT_ERROR` (`Tool with ID '<id>' not found`).
2. It finds the `MethodInfo` with the tool ID. If it does not find one, it returns `AGENT_ERROR`.
3. For each method parameter, in declaration order:
   - It finds the first `ParamPair` with the same name. The comparison is exact and case-sensitive.
   - If there is no match, it returns `AGENT_ERROR` (`Missing parameter '<name>' for tool '<id>'`).
   - It converts the string value with `Convert.ChangeType(value, parameterType)`.
4. The agent ignores parameters from the LLM that the method does not declare.
5. If a conversion throws, the agent returns `TOOL_ERROR` (`Error executing tool: <message>`).

`Convert.ChangeType` has these effects:

- It supports `IConvertible` types only. Examples are `string`, `int`, `double`, `bool`, `DateTime`, and `decimal`.
- It does not support `enum`, `Guid`, `Nullable<T>`, arrays, or complex objects. These types cause a conversion fault.
- It uses the current thread culture. Thus, `"1.5"` can fail to convert to `double` on a machine with a comma decimal separator.
- C# default parameter values have no effect. Each parameter must have a value from the LLM.

### 8.2 Method execution

The agent calls `MethodInfo.Invoke(null, values)` inside `Task.Run`.
Thus, a synchronous tool runs on a thread-pool thread, and it does not block other steps in the wave.

The agent processes the return value with these rules:

| Return type | Behavior |
|---|---|
| `T` (synchronous) | The agent uses the value. |
| `void` | The result is null. |
| `Task` | The agent waits for the task. The result is null. |
| `Task<T>` | The agent waits for the task and reads `Result` by reflection. |
| `ValueTask` / `ValueTask<T>` | The agent does not wait. The result is the `ValueTask` object. Do not use this return type. |

If the result is null, the agent returns `TOOL_RESULT` with the text `Tool ran successfully but returned null.`
Else, it returns `TOOL_RESULT` with `result.ToString()`.
Thus, a tool that returns a complex object must override `ToString()`, or it must return a string (for example, JSON).

If the method throws, the agent removes the `TargetInvocationException` wrapper.
It returns `TOOL_ERROR` with the message of the inner exception.

### 8.3 Retry policy

`InvokeToolWithRetryAsync` calls `InvokeToolAsync` one time.
If the result type is `TOOL_ERROR`, it calls the tool again, up to `MaxToolRetries` more times.
There is no delay between attempts. The parameters are the same in each attempt.

| Fault | Message type | Retried |
|---|---|---|
| Unknown tool ID | `AGENT_ERROR` | No |
| Missing parameter | `AGENT_ERROR` | No |
| Parameter conversion fault | `TOOL_ERROR` | Yes |
| Exception in the tool | `TOOL_ERROR` | Yes |

A conversion fault is deterministic. A retry of a conversion fault always fails again.
A tool with side effects (for example, a database write) can run more than one time.
Make such tools idempotent, or set `MaxToolRetries` to 0.

---

## 9. Messages, history, and state

### 9.1 Message types

`Message` is a `record struct` with `Type` (`EMessageType`) and `Content` (`string`).

| Type | Producer | Meaning | `PrettyString()` prefix |
|---|---|---|---|
| `USER` | `ProcessMessage` | Input from the host. | `User: ` |
| `AGENT` | `ProcessMessage` | Plain-text answer from the LLM. | `Agent: ` |
| `AGENT_PLAN` | `ProcessMessage` | Text form of a valid plan, from `Describe()`. | `Agent Plan:\n` |
| `TOOL_RESULT` | `InvokeToolAsync` (through the executor) | Successful step output, with the `[stepId]` prefix. | `Tool Result: ` |
| `TOOL_ERROR` | `InvokeToolAsync`, `ExecuteStep` | Tool fault, conversion fault, or skipped step. | `Tool Error: ` |
| `AGENT_ERROR` | `ProcessMessage`, `InvokeToolAsync`, executor | Invalid plan, binding fault, or exception in the loop. | `Agent Error: ` |

`Describe()` writes one line for each step: `s3: summarise(text={{s1}}) [after s1]`.

### 9.2 Two histories

There are two independent histories:

| History | Owner | Content | Size limit |
|---|---|---|---|
| Chat history (`Agent.ChatHistory`) | `Agent` | All `Message` values, for the host and the UI. | `MaxChatHistorySize`. The agent removes the oldest entry when the count is more than the limit. |
| Conversation history | Each LLM client | System prompt, all prompts from the agent, and all LLM replies. | **No limit.** |

The LLM never reads the chat history. The LLM reads only the conversation history of its client.
Thus, `MaxChatHistorySize` does not decrease the number of tokens sent to the LLM.
In a long session, the conversation history increases until the provider rejects the request for context length.

Each iteration adds two turns to the conversation history: the agent prompt and the LLM reply.

### 9.3 Status model

```mermaid
stateDiagram-v2
    [*] --> LOADING: constructor
    LOADING --> IDLE: constructor complete
    IDLE --> THINKING: ProcessMessage
    THINKING --> WORKING: valid plan
    WORKING --> THINKING: next iteration
    THINKING --> THINKING: invalid plan
    THINKING --> IDLE: plain-text answer / final answer / exception
    WORKING --> IDLE: exception
```

`Status` is a plain property. It has no lock and no change event.
Read it in `OnMessageReceived` or poll it.

### 9.4 Callback points

The agent calls `OnMessageReceived` (type `Func<Task>?`) at these points:

1. After it adds the `USER` message.
2. After it adds the final `AGENT` message.
3. After it adds an `AGENT_ERROR` message for an invalid plan.
4. After it adds the `AGENT_PLAN` message.
5. After it adds all step results of one plan.
6. After it adds an `AGENT_ERROR` message for an exception.

The agent waits for each callback before it continues.
A slow callback makes the full loop slow.
The callback gets no arguments. Read `ChatHistory` and `Status` to find the change.

---

## 10. LLM client layer

### 10.1 Contract

```csharp
public interface ILLMClient : IDisposable {
    Task<string> Send(string message);
}
```

An implementation must obey these rules:

- It gets the system prompt one time, at construction.
- It keeps the conversation history. Each `Send` adds the user turn and the reply.
- It returns the reply text only.
- It throws on a transport fault or an API fault. The agent changes the exception into an `AGENT_ERROR` message.

The agent does not call `Dispose` on the client.
The client lives for the full life of the agent.

### 10.2 Built-in clients

| Client | Endpoint | Credentials | System prompt location | Fault behavior |
|---|---|---|---|---|
| `OllamaClient` | `http://localhost:11434/api/chat` (fixed), `stream = false` | None | First history entry, role `system` | No HTTP status check. A bad response causes a deserialization fault or a null reference fault. |
| `GeminiClient` | Google GenAI SDK (`Google.GenAI`) | From the environment, as the SDK specifies | `GenerateContentConfig.SystemInstruction` | SDK exceptions go to the caller. An empty candidate list gives an empty string. |
| `OpenAIClient` | `https://api.openai.com/v1/chat/completions` | `OPENAI_API_KEY` (constructor throws if not set) | First history entry, role `system` | Throws `HttpRequestException` on a non-success status. |
| `AnthropicClient` | `https://api.anthropic.com/v1/messages`, version `2023-06-01`, `max_tokens = 4096` | `ANTHROPIC_API_KEY` (constructor throws if not set) | Top-level `system` field | Throws `HttpRequestException` on a non-success status. Uses the first `text` content block only. |

The HTTP clients have a timeout of 5 minutes.
Each client makes its own `HttpClient`.
No client uses streaming, temperature control, or native tool calling.

### 10.3 Add a backend

Use one of these two procedures.

**Procedure A: no change to the framework (recommended for custom or test backends)**

1. Write a class that implements `ILLMClient`.
2. Set `AgentConfig.LLMClientFactory = systemPrompt => new MyClient(systemPrompt);`.
3. Set `Model` to any value. `Model` is a required property, but the agent ignores it in this case.

**Procedure B: built-in backend**

1. Add a value to `EModel` in `src/Ragent/LLMClients/EModel.cs`.
2. Write the client in `src/Ragent/LLMClients/<Provider>/`.
3. Add a case to the `CreateClient` switch in `src/Ragent/Agent/Agent.cs`.
4. Add tests in `test/Ragent.Tests/LLMClients/`.

---

## 11. Configuration reference

All properties are on `Ragent.Config.AgentConfig`.

| Property | Type | Default | Effect |
|---|---|---|---|
| `Model` | `EModel` | (required) | Selects the built-in client. Ignored when `LLMClientFactory` is set. |
| `LLMClientFactory` | `Func<string, ILLMClient>?` | `null` | Makes the client from the final system prompt. Has precedence over `Model`. |
| `MaxIterations` | `int` | `5` | Maximum number of plan iterations in one `ProcessMessage` call. Values less than 1 give 1. |
| `MaxParallelTools` | `int` | `4` | Maximum number of tools that run at the same time in one wave. Values less than 1 give 1. |
| `MaxToolRetries` | `ushort` | `1` | Number of additional attempts after a `TOOL_ERROR`. |
| `ExtraSystemInstructions` | `string?` | `null` | Text added to the end of the embedded prompt. Ignored when `SystemPromptOverride` is set. |
| `SystemPromptOverride` | `string?` | `null` | Replaces the embedded prompt. Include `{tools}` to get the tool list. |
| `MaxChatHistorySize` | `int?` | `null` (no limit) | Maximum entries in `ChatHistory`. Does not change the LLM conversation history. |
| `ToolIdsBlackList` | `List<string>` | empty | Tool IDs that the agent does not discover. |
| `AdditionalAssemblies` | `List<Assembly>` | empty | More assemblies to scan for tools. |

The agent reads the configuration during construction and during each `ProcessMessage` call.
It keeps a reference to the configuration object, not a copy.
Thus, a change to `MaxIterations`, `MaxParallelTools`, `MaxToolRetries`, or `MaxChatHistorySize` after construction has an effect on the next call.
A change to the other properties after construction has no effect.

---

## 12. Error handling summary

| Fault | Where detected | Result in chat history | Does the LLM see it? | Loop effect |
|---|---|---|---|---|
| LLM transport or API fault | LLM client `Send` | `AGENT_ERROR` (exception message) | No | `ProcessMessage` ends. |
| Response is not a plan | `PlanParser` | `AGENT` (response text) | — | `ProcessMessage` ends. |
| Plan fails validation | `WorkflowExecutor.Validate` | `AGENT_ERROR` | Yes, in the correction prompt | Next iteration. |
| Unknown tool or missing parameter | `InvokeToolAsync` | `AGENT_ERROR` for the step | Yes, in the results prompt | Dependent steps are skipped. |
| Conversion fault or tool exception | `InvokeToolAsync` | `TOOL_ERROR` for the step (after retries) | Yes, in the results prompt | Dependent steps are skipped. |
| Dependency failed | `ExecuteStep` | `TOOL_ERROR` ("Skipped") | Yes, in the results prompt | — |
| Iteration budget used | `ProcessMessage` | `AGENT` (forced final answer) | — | `ProcessMessage` ends. |
| Exception in the first callback | `ProcessMessage` | `USER` only | No | Exception goes to the host. |
| Missing API key | Client constructor | — | — | `Agent` constructor throws. |

---

## 13. Concurrency and thread safety

- **One call at a time.** `ProcessMessage` is not reentrant.
  The chat history is a `List<Message>`. The LLM client histories are also `List<T>`.
  Two parallel calls on one agent can corrupt these lists and mix the conversation turns.
  The host must serialize calls for each agent. The web sample uses one `SemaphoreSlim(1, 1)` for each conversation.
- **Parallel tools.** Tools in one wave run in parallel on thread-pool threads.
  A tool must be thread-safe if two steps in a plan can call it at the same time.
- **Executor state.** The executor keeps its state in `ConcurrentDictionary` objects. It makes a new `SemaphoreSlim` for each plan.
- **History writes.** The agent adds the step results to the chat history only after `ExecuteAsync` is complete.
  Thus, the history writes occur on one logical flow.
- **No cancellation.** `ProcessMessage` has no `CancellationToken`. The agent cannot stop a call that is in progress.
  A host timeout (as in the web sample) stops the wait only. The work continues in the background.
- **`ConfigureAwait(false)`.** The core loop uses `ConfigureAwait(false)`.
  Thus, `OnMessageReceived` can run on a thread-pool thread.
  A UI host must send UI updates to its UI thread.

---

## 14. Tool authoring rules

1. Put the method in a `public` class with the `[ToolCollection]` attribute.
2. Make the method `public static`. The class must declare it directly.
3. Add `[Tool(Id = "...", Name = "...", Description = "...")]`. All three properties are required.
4. Make the tool ID unique across all scanned assemblies (section 16, item L1).
5. Add `[ToolParam(Description = "...")]` to each parameter. The LLM uses this text to select the values.
6. Use `IConvertible` parameter types only (section 8.1).
7. Return `string`, a primitive, or `Task<T>` of these types. Do not return `ValueTask`.
8. If the tool is not in the entry assembly or the Ragent core assembly, add its assembly to `AdditionalAssemblies`.
9. Make the tool thread-safe. If the tool has side effects, make it idempotent.

Example:

```csharp
[ToolCollection]
public class MathTools {
    [Tool(Id = "square_root", Name = "Square root", Description = "Returns the square root of a number.")]
    public static double SquareRoot([ToolParam(Description = "A number that is zero or more")] double value)
        => Math.Sqrt(value);
}
```

---

## 15. Security considerations

- **Tool execution.** The LLM selects the tools and the parameter values. Treat all parameter values as untrusted input.
  A tool that runs SQL, shell commands, or file operations must validate its input.
- **Tool exposure.** The agent exposes every discovered tool, and the Ragent core assembly and the entry assembly are always scanned.
  Use `ToolIdsBlackList` to remove tools that a given agent must not use.
- **Prompt injection.** Tool outputs go back to the LLM without change.
  Text from an external source (for example, a scraped web page) can contain instructions for the LLM.
  Those instructions can change the next plan. The framework has no filter for this.
- **Secrets.** The OpenAI and Anthropic clients read API keys from environment variables.
  The keys are not in `AgentConfig` and the agent does not log them.
- **Logs.** The agent logs each plan with its parameter values at `Information` level.
  If parameters contain sensitive data, set the log level for `Ragent.Agent.Agent` higher than `Information`.
- **Error text.** `AGENT_ERROR` and `TOOL_ERROR` messages contain raw exception text.
  This text can contain internal details. Do not show it to untrusted users. The web sample replaces this text before display.

---

## 16. Known limitations and open issues

These items are present in revision `65a1f0d`.

| ID | Item | Location | Effect |
|---|---|---|---|
| L1 | Duplicate tool IDs are not detected. `AvailableTools` keeps all copies. `_toolMethods` keeps the last copy. `InvokeToolAsync` uses the first `ToolInfo` but the last `MethodInfo`. | `src/Ragent/Agent/Agent.cs:294`, `:208` | The agent can bind the parameters of one method to a different method. |
| L2 | When the iteration budget ends after a plan execution, the agent does not send the last results to the LLM. The final prompt contains only the budget text. | `src/Ragent/Agent/Agent.cs:120`, `:164` | The final answer does not include the results of the last plan. |
| L3 | The LLM conversation history has no size limit. `MaxChatHistorySize` applies only to `ChatHistory`. | LLM clients | Long sessions fail with a context-length error and cost more tokens. |
| L4 | A parameter conversion fault is a `TOOL_ERROR`, so the agent retries it. | `src/Ragent/Agent/Agent.cs:192`, `:226` | Each retry fails again. |
| L5 | `Convert.ChangeType` uses the current culture and supports `IConvertible` types only. | `src/Ragent/Agent/Agent.cs:226` | Numeric conversion depends on the machine locale. `enum` and `Guid` parameters do not work. |
| L6 | `ValueTask` return values are not awaited. | `InvokeToolAsync` | The result text is the type name of the `ValueTask`. |
| L7 | The tool list shows the parameter description or the type, not both. | `src/Ragent/Agent/Agent.cs:96` | The LLM does not know the expected type of a described parameter. |
| L8 | Waves are barriers. | `WorkflowExecutor.ExecuteAsync` | A step can wait for steps that it does not depend on. |
| L9 | `ProcessMessage` has no `CancellationToken` and is not reentrant. | `Agent.ProcessMessage` | Hosts must serialize calls. Hosts cannot stop work in progress. |
| L10 | The agent does not dispose the LLM client. | `Agent` | Each agent keeps an `HttpClient` until the garbage collector finalizes it. |
| L11 | The finalizer `~Agent` writes to the logger. | `src/Ragent/Agent/Agent.cs:356` | The logger can be disposed at that time. Finalizer faults can stop the process. |
| L12 | `OllamaClient` has a fixed URL and does not check the HTTP status. | `OllamaClient.cs` | A remote Ollama server is not supported. An HTTP fault gives an unclear exception. |
| L13 | `ToolResult<T>` and `EResponseStatus` are not used. Their properties are private. | `src/Ragent/Reflection/` | Dead code. |
| L14 | The first `OnMessageReceived` call is outside the `try` block. | `src/Ragent/Agent/Agent.cs:116` | A callback exception goes to the host, and `Status` stays at `THINKING`. |
| L15 | A malformed plan is shown as plain text. | `PlanParser.TryParse` | The user sees raw JSON. The LLM does not get a correction prompt. |

---

## 17. Test strategy

| Project | Scope |
|---|---|
| `test/Ragent.Tests` | Core framework. Areas: discovery, configuration, tool calls, the message loop, the plan parser, output references, the executor, messages, and the OpenAI and Anthropic clients. |
| `test/Ragent.Tools.Tests` | Built-in tools. At revision `65a1f0d`, this project contains no test files. |

The tests use these methods:

- `NullLogger<Agent>` replaces a real logger.
- `test/Ragent.Tests/Tools/DummyTools.cs` gives known tools for discovery and invocation:
  `DummyCalculatorTool`, `DummyFailingTool`, `DummyAsyncTool`, `DummyThrowingTool`, and `DummySlowTool`.
- `LLMClientFactory` supplies a fake `ILLMClient` that returns scripted replies. Thus, loop tests do not need a network.
- `InternalsVisibleTo("Ragent.Tests")` gives the tests access to internal members, for example `ComputeWaves` and `StripCodeFences`.

To run the tests, use this command:

```bash
dotnet test Agent.sln
```

---

## 18. Build and release

- `global.json` sets SDK `10.0.112` with `rollForward: latestPatch`.
- `Directory.Build.props` puts all build output in the root `bin/` and `obj/` folders.
- The build embeds `Prompts/tool_picker_prompt.md` as a manifest resource in `Ragent.dll`.
- `.github/workflows/ci.yml` builds and tests the solution.
- `.github/workflows/publish.yml` starts on a tag that matches `v*`. It builds and tests the solution.
  It then packs `Ragent` and `Ragent.Tools` with the version from the tag and pushes them to NuGet.
- Each package uses its README from `docs/` (`RAGENT_NUGET_README.md` and `RAGENT_TOOLS_NUGET_README.md`).
