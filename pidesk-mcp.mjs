import { createInterface } from "node:readline";
import {
  abortSession,
  closeSession,
  configureSession,
  focusSession,
  getHostStatus,
  listModels,
  listSessions,
  listWorkspaces,
  openSession,
  readSession,
  sendMessage,
} from "./pidesk-core.mjs";

const SERVER_INFO = {
  name: "pidesk",
  version: "1.0.0",
};

const TOOLS = [
  {
    name: "list_workspaces",
    description:
      "List all PiDesk workspaces (project directories) along with open terminal count, running count, and total persisted Pi sessions.",
    inputSchema: {
      type: "object",
      properties: {},
      additionalProperties: false,
    },
  },
  {
    name: "list_sessions",
    description:
      "List PiDesk live and/or historical Pi sessions with state (working/idle/starting/closed), model, thinkingLevel, turnSeq, sessionId, and tag.",
    inputSchema: {
      type: "object",
      properties: {
        query: {
          type: "string",
          description: "Optional case-insensitive filter across sessionId, shortId, tag, workspace, cwd, title, or firstMessage.",
        },
        workspace: {
          type: "string",
          description: "Optional workspace path or folder name filter.",
        },
        includeClosed: {
          type: "boolean",
          description: "Include persisted closed sessions from ~/.pi/agent/sessions (default false).",
        },
        limit: {
          type: "integer",
          description: "Maximum sessions to return (default 50).",
          minimum: 1,
          maximum: 500,
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "list_models",
    description:
      "List available Pi models (queries live CPA-discovered ModelRegistry if a PiDesk session is open, otherwise reads ~/.pi/agent/models.json).",
    inputSchema: {
      type: "object",
      properties: {
        target: {
          type: "string",
          description: "Optional target session (sessionId, tag, shortId, or unique workspace/title) to inspect live models from.",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "open_session",
    description:
      "Open a new Pi session (automatically adding its workspace in PiDesk if new) or reopen an existing persisted Pi session inside PiDesk. Waits until the session inbox is ready.",
    inputSchema: {
      type: "object",
      properties: {
        cwd: {
          type: "string",
          description: "Working directory (required when creating a new session; optional when reopening by sessionId/sessionFile).",
        },
        sessionId: {
          type: "string",
          description: "Existing Pi sessionId (or unique >=8-char suffix) to reopen.",
        },
        sessionFile: {
          type: "string",
          description: "Existing Pi session .jsonl file path to reopen.",
        },
        activate: {
          type: "boolean",
          description: "Focus this terminal tab in PiDesk (default false so background work does not steal desktop focus).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "configure_session",
    description:
      "Switch model, thinkingLevel, or display sessionName on a live PiDesk Pi session without restarting it.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
        model: {
          type: "string",
          description: "Model spec, e.g. 'custom/deepseek-flash' or 'gpt-6.2-sol'.",
        },
        thinkingLevel: {
          type: "string",
          enum: ["off", "minimal", "low", "medium", "high", "xhigh", "max"],
          description: "Optional thinking level to set.",
        },
        sessionName: {
          type: "string",
          description: "Optional display name for the Pi session.",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "send_message",
    description:
      "Send a task or follow-up prompt into a live PiDesk Pi session non-blockingly. Returns baseTurnSeq and the exact background waitCommand to watch for agent_settled.",
    inputSchema: {
      type: "object",
      required: ["target", "message"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
        message: {
          type: "string",
          description: "Prompt text to deliver into the Pi terminal session.",
        },
        mode: {
          type: "string",
          enum: ["followUp", "steer", "idle"],
          description: "Delivery mode: followUp (default, queued after current turn), steer (inject immediately), or idle (fail if busy).",
        },
        expandPromptTemplates: {
          type: "boolean",
          description: "Whether Pi expands prompt templates/slash commands (default true).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "read_session",
    description:
      "Read recent turns and the latest assistant response from a Pi session JSONL file (works whether live or closed).",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target session (sessionId, tag, shortId, sessionFile, or unique workspace/title).",
        },
        turns: {
          type: "integer",
          description: "Number of recent user turns to include (default 6).",
          minimum: 1,
          maximum: 50,
        },
        maxChars: {
          type: "integer",
          description: "Maximum characters per message block (default 4000).",
          minimum: 200,
          maximum: 32000,
        },
        includeToolCalls: {
          type: "boolean",
          description: "Include compact tool call names and tool errors (default true).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "abort_session",
    description: "Abort the currently running agent turn inside a live PiDesk Pi session.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "focus_session",
    description: "Switch the visible right-hand Windows Terminal tab in PiDesk to the target live session.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
      },
      additionalProperties: false,
    },
  },
  {
    name: "close_session",
    description: "Close a live Pi terminal tab in PiDesk while preserving its persisted session history.",
    inputSchema: {
      type: "object",
      required: ["target"],
      properties: {
        target: {
          type: "string",
          description: "Target live session (sessionId, tag, shortId, or unique workspace/title).",
        },
      },
      additionalProperties: false,
    },
  },
];

async function callTool(name, args = {}) {
  switch (name) {
    case "list_workspaces":
      return { host: getHostStatus(), workspaces: listWorkspaces() };
    case "list_sessions":
      return {
        host: getHostStatus(),
        sessions: listSessions({
          query: args.query || "",
          workspace: args.workspace || "",
          includeClosed: Boolean(args.includeClosed),
          limit: typeof args.limit === "number" ? args.limit : 50,
        }),
      };
    case "list_models":
      return await listModels(args.target);
    case "open_session":
      return await openSession({
        cwd: args.cwd,
        sessionId: args.sessionId,
        sessionFile: args.sessionFile,
        activate: Boolean(args.activate),
      });
    case "configure_session":
      return await configureSession(args.target, {
        model: args.model,
        thinkingLevel: args.thinkingLevel,
        sessionName: args.sessionName,
      });
    case "send_message":
      return await sendMessage(args.target, args.message, {
        mode: args.mode || "followUp",
        expandPromptTemplates: args.expandPromptTemplates !== false,
      });
    case "read_session":
      return readSession(args.target, {
        turns: typeof args.turns === "number" ? args.turns : 6,
        maxChars: typeof args.maxChars === "number" ? args.maxChars : 4000,
        includeToolCalls: args.includeToolCalls !== false,
      });
    case "abort_session":
      return await abortSession(args.target);
    case "focus_session":
      return await focusSession(args.target);
    case "close_session":
      return await closeSession(args.target);
    default:
      throw new Error(`Unknown tool: ${name}`);
  }
}

function sendResponse(id, result) {
  process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", id, result })}\n`);
}

function sendError(id, code, message) {
  process.stdout.write(`${JSON.stringify({ jsonrpc: "2.0", id, error: { code, message } })}\n`);
}

async function handleMessage(msg) {
  if (!msg || typeof msg !== "object") return;
  const { id, method, params } = msg;
  const hasId = id !== undefined && id !== null;

  if (method === "notifications/initialized" || method === "notifications/cancelled") {
    return;
  }

  if (!hasId) {
    return;
  }

  try {
    if (method === "initialize") {
      sendResponse(id, {
        protocolVersion: params?.protocolVersion || "2024-11-05",
        capabilities: { tools: {} },
        serverInfo: SERVER_INFO,
      });
      return;
    }

    if (method === "ping") {
      sendResponse(id, {});
      return;
    }

    if (method === "tools/list") {
      sendResponse(id, { tools: TOOLS });
      return;
    }

    if (method === "tools/call") {
      const toolName = params?.name;
      const toolArgs = params?.arguments && typeof params.arguments === "object" ? params.arguments : {};
      try {
        const result = await callTool(toolName, toolArgs);
        sendResponse(id, {
          content: [{ type: "text", text: JSON.stringify(result, null, 2) }],
          isError: false,
        });
      } catch (err) {
        const message = err instanceof Error ? err.message : String(err);
        sendResponse(id, {
          content: [{ type: "text", text: message }],
          isError: true,
        });
      }
      return;
    }

    sendError(id, -32601, `Method not found: ${method}`);
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err);
    sendError(id, -32603, message);
  }
}

const rl = createInterface({ input: process.stdin, crlfDelay: Infinity });
rl.on("line", (line) => {
  const trimmed = line.trim();
  if (!trimmed) return;
  let parsed;
  try {
    parsed = JSON.parse(trimmed);
  } catch (err) {
    process.stderr.write(`Invalid JSON-RPC input: ${err instanceof Error ? err.message : String(err)}\n`);
    return;
  }
  void handleMessage(parsed);
});
