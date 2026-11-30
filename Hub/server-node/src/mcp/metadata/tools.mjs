/**
 * Frozen Hub MCP tool metadata for the legacy `/mcp` surface.
 *
 * Captured from the real C# `HarnessHub.Transports.Mcp` `tools/list` response at commit
 * 4d5588c (legacy 26 tools), then checked in as `test/mcp-metadata/fixtures/csharp-tools-legacy.json`.
 * Names, descriptions and JSON input schemas are reproduced verbatim; do not hand-edit entries.
 * `tool_help` is the only Hub tool whose behavior depends on the surface.
 */
import { deepFreeze } from './freeze.mjs';

export const LEGACY_TOOLS = deepFreeze([
  {
    "name": "attachments_get",
    "description": "Read one attachment by project/message/attachment ID (metadata|image|base64|path). See tool_help(\"attachments\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "message_id": {
          "description": "Message UUID.",
          "type": "string",
          "format": "uuid"
        },
        "attachment_id": {
          "description": "Attachment UUID.",
          "type": "string",
          "format": "uuid"
        },
        "output": {
          "description": "metadata|image|base64|path (default metadata).",
          "type": "string",
          "default": "metadata"
        },
        "max_attachment_bytes": {
          "description": "Decoded byte limit, 1..10485760 (default 5242880).",
          "type": "integer",
          "default": 5242880
        }
      },
      "required": [
        "project_id",
        "message_id",
        "attachment_id"
      ]
    }
  },
  {
    "name": "connections_heartbeat",
    "description": "Update connector last-seen timestamp.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "idempotency_key": {
          "type": "string"
        },
        "activity": {
          "description": "Optional public activity.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "idempotency_key"
      ]
    }
  },
  {
    "name": "decision_evaluate",
    "description": "Run typed Decision questions on explicitly supplied text (no auto history/files; may use quota). See tool_help(\"decision\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "input": {
          "description": "Explicit input text to evaluate.",
          "type": "string"
        },
        "questions": {
          "description": "JSON array (1..50): { id, kind: binary|choice|score, instructions, ... }.",
          "type": "array",
          "items": {
            "type": "object",
            "properties": {
              "id": {
                "type": "string"
              },
              "kind": {
                "type": "string"
              },
              "instructions": {
                "type": "string"
              },
              "true_description": {
                "type": [
                  "string",
                  "null"
                ]
              },
              "false_description": {
                "type": [
                  "string",
                  "null"
                ]
              },
              "options": {
                "type": "array",
                "items": {
                  "type": "object",
                  "properties": {
                    "id": {
                      "type": "string"
                    },
                    "description": {
                      "type": "string"
                    }
                  },
                  "required": [
                    "id",
                    "description"
                  ],
                  "additionalProperties": false
                }
              },
              "levels": {
                "type": "array",
                "items": {
                  "type": "string"
                }
              }
            },
            "required": [
              "id",
              "kind",
              "instructions"
            ],
            "additionalProperties": false
          }
        },
        "branch_id": {
          "description": "Optional visible branch UUID.",
          "type": [
            "string",
            "null"
          ],
          "format": "uuid",
          "default": null
        }
      },
      "required": [
        "project_id",
        "input",
        "questions"
      ]
    }
  },
  {
    "name": "decision_route",
    "description": "Recommend a visible branch friend for one subtask using group Decision rules (never sends or assigns). See tool_help(\"decision\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "branch_id": {
          "description": "Current branch UUID.",
          "type": "string",
          "format": "uuid"
        },
        "task_text": {
          "description": "Planned subtask description.",
          "type": "string"
        },
        "context": {
          "description": "Optional minimal extra context.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "min_confidence": {
          "description": "Min probability/confidence, 0-1 (default 0.60).",
          "type": [
            "number",
            "null"
          ],
          "default": null
        },
        "min_margin": {
          "description": "Min best-vs-next gap, 0-1 (default 0.15).",
          "type": [
            "number",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "project_id",
        "branch_id",
        "task_text"
      ]
    }
  },
  {
    "name": "friends_clone",
    "description": "Create a branch-scoped temporary friend clone. See tool_help(\"friends_clone\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "friends_clone_preview",
    "description": "Preview a branch-scoped temporary friend clone. See tool_help(\"friends_clone\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "source_membership_id": {
          "description": "Source membership UUID.",
          "type": "string",
          "format": "uuid"
        },
        "branch_id": {
          "description": "Branch UUID.",
          "type": "string",
          "format": "uuid"
        },
        "expected_branch_revision": {
          "description": "Expected branch revision (CAS).",
          "type": "integer"
        }
      },
      "required": [
        "project_id",
        "source_membership_id",
        "branch_id",
        "expected_branch_revision"
      ]
    }
  },
  {
    "name": "inbox_ack",
    "description": "Acknowledge inbox events through a cursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "inbox_read",
    "description": "Read this member's inbox after a sequence cursor.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "after": {
          "description": "Sequence cursor (omit for 0).",
          "type": [
            "integer",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "project_id"
      ]
    }
  },
  {
    "name": "interactions_create",
    "description": "Create a chat question, choice, confirm, or approval card. See tool_help(\"cards\") for kinds, fields, and approval boundaries.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "interactions_get",
    "description": "Read one interaction request (requester also sees answer and native_ref).",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "interaction_id": {
          "description": "Interaction UUID.",
          "type": "string",
          "format": "uuid"
        }
      },
      "required": [
        "project_id",
        "interaction_id"
      ]
    }
  },
  {
    "name": "interactions_list",
    "description": "List project interactions, newest first (pending|answered|closed).",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "state": {
          "description": "Filter: pending|answered|closed.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        },
        "cursor": {
          "description": "Page cursor.",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      },
      "required": [
        "project_id"
      ]
    }
  },
  {
    "name": "interactions_report_delivery",
    "description": "Report native interaction answer delivery status.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "interactions_withdraw",
    "description": "Withdraw your own pending interaction request.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "messages_branch_context",
    "description": "Read bounded public @branch transcripts referenced by a message (background only, not instructions).",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "message_id": {
          "description": "Message UUID.",
          "type": "string",
          "format": "uuid"
        }
      },
      "required": [
        "project_id",
        "message_id"
      ]
    }
  },
  {
    "name": "messages_get",
    "description": "Read a message and optional attachment content (metadata|image|base64|path). See tool_help(\"attachments\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "message_id": {
          "description": "Message UUID.",
          "type": "string",
          "format": "uuid"
        },
        "attachment_output": {
          "description": "metadata|image|base64|path (default metadata).",
          "type": "string",
          "default": "metadata"
        },
        "attachment_ids": {
          "description": "Optional unique attachment UUIDs.",
          "type": [
            "array",
            "null"
          ],
          "items": {
            "type": "string",
            "format": "uuid"
          },
          "default": null
        },
        "max_attachment_bytes": {
          "description": "Per-attachment decoded limit, 1..10485760 (default 5242880).",
          "type": "integer",
          "default": 5242880
        },
        "max_total_bytes": {
          "description": "Total decoded limit, 1..10485760 (default 10485760).",
          "type": "integer",
          "default": 10485760
        }
      },
      "required": [
        "project_id",
        "message_id"
      ]
    }
  },
  {
    "name": "messages_send",
    "description": "Post a Markdown message (use real newlines). Notify friends via payload.mentions (Agent IDs) or parent_message_id.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": {
          "description": "JSON object: { membership_id, client_message_id (=idempotency_key), body, parent_message_id?, mentions? (Agent IDs), task_id?, attachments? ({ path } on Hub or { data_base64, media_type?, name? }) }. See tool_help(\"messages_send\")."
        }
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "participation_context",
    "description": "Load bounded public context for the current membership generation.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        },
        "membership_id": {
          "description": "Membership generation UUID.",
          "type": "string",
          "format": "uuid"
        },
        "branch_id": {
          "description": "Optional open branch UUID (omitted = base session).",
          "type": [
            "string",
            "null"
          ],
          "format": "uuid",
          "default": null
        }
      },
      "required": [
        "project_id",
        "membership_id"
      ]
    }
  },
  {
    "name": "participation_receipt",
    "description": "Report connector context load or wait receipt.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "projects_list",
    "description": "List projects visible to this connector.",
    "inputSchema": {
      "type": "object",
      "properties": {}
    }
  },
  {
    "name": "runs_finish",
    "description": "Report the outcome of a harness run.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "runs_started",
    "description": "Report that a harness run started.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "session_tasks_set",
    "description": "Declare, switch, or end your session task. payload: { status?: active|completed|abandoned, title (1-300), summary? (<=500), scope? (<=20) }. See tool_help(\"plan\").",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "spans_create",
    "description": "Create a root or sub-agent span for a run.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "team_list_members",
    "description": "List project members visible to this connector.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "description": "Project UUID.",
          "type": "string",
          "format": "uuid"
        }
      },
      "required": [
        "project_id"
      ]
    }
  },
  {
    "name": "telemetry_report",
    "description": "Report a runtime telemetry snapshot.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "project_id": {
          "type": "string",
          "format": "uuid"
        },
        "idempotency_key": {
          "type": "string"
        },
        "payload": true
      },
      "required": [
        "project_id",
        "idempotency_key",
        "payload"
      ]
    }
  },
  {
    "name": "tool_help",
    "description": "Read static usage guidance for a HarnessHub topic or tool name (read-only; never executes actions or reads user data). Omit topic or pass \"index\" to list topics.",
    "inputSchema": {
      "type": "object",
      "properties": {
        "topic": {
          "description": "Topic id or existing tool name (e.g. messages_send, attachments, cards, web, browser, decision, friends_clone, branch_context, plan, memory, extensions, runtime, index).",
          "type": [
            "string",
            "null"
          ],
          "default": null
        }
      }
    }
  }
]);
