"use strict";
const { z } = require("zod");
const { toolSchemas } = require("./toolSchemas");

// The legacy implementation remains available for upstream comparison, but only
// this fixed offline surface is advertised or callable by an MCP client.
const actions = {
  xae: ["status", "open_solution", "save_all", "error_list", "dialog_probe"],
  xae_build: ["build"],
  tc_tree: ["get", "children"],
  plc_pou: ["tree", "get_decl", "get_impl", "create", "set_decl", "set_impl"],
};
const fields = {
  xae: ["solutionPath", "closeExisting", "limit", "severityFilter"],
  xae_build: ["timeoutMs"],
  tc_tree: ["path"],
  plc_pou: ["path", "parent", "name", "subType", "language", "declText", "implText", "depth", "plcPath", "range", "grep"],
};
const descriptions = {
  xae: "Pinned XAE session: status, open_solution (same solution only; closeExisting reloads owned writable session), save_all, error_list, dialog_probe (report only). Production session is read-only. No dialog clicks or arbitrary commands.",
  xae_build: "Offline PLC build only, in the explicitly configured writable solution. Returns build result; use xae.error_list for diagnostics. No activation or download.",
  tc_tree: "Read PLC project tree identity or children; paths use ^ separators. No tree mutations or XML writes.",
  plc_pou: "Read PLC tree/declarations/ST. Create ST FB (604), direct FB Method (609), ENUM (605), STRUCT (606) or GVL (615) through official XAE APIs. Library profiles also support folders (601), functions (603), interfaces (618), interface methods (610), properties (611/612), and ST Get/Set accessors (613/614). Create interface markers (654/655) using Get or Set and read only the parent signature. Save new owners before adding members. Existing ST Methods inside FB folders require exact startup authorization and verified folder/FB ancestry; nested creation is disabled. Method/DUT/GVL edits require expectedHash from a full-content read; declaration-only creation uses expectedHash=absent then set_decl. Writes require startup-pinned solution, exact object roots and TE1000_PLC_WRITE_TYPES. ALIAS (623) remains disabled.",
};
const offlineSchemas = {};
for (const [name, allowed] of Object.entries(actions)) {
  const inputSchema = { action: z.enum(allowed) };
  for (const field of fields[name]) inputSchema[field] = toolSchemas[name].inputSchema.shape[field];
  if (name === "xae_build") inputSchema.waitForFinish = z.literal(true).default(true);
  if (name === "plc_pou") {
    inputSchema.subType = z.union([z.literal(604), z.literal(609), z.literal(606), z.literal(605), z.literal(615), ...[601,603,610,611,612,613,614,618,654,655].map(t => z.literal(t))]).optional();
    inputSchema.returnType = z.string().optional();
    inputSchema.expectedHash = z.string().optional();
    inputSchema.language = z.literal(1).optional();
    inputSchema.depth = z.number().int().min(1).max(32).optional();
  }
  offlineSchemas[name] = { description: descriptions[name], inputSchema: z.object(inputSchema).strict(), annotations: { readOnlyHint: name === "tc_tree", destructiveHint: false, openWorldHint: false } };
}
for (const name of ["project_changes", "project_save_preview", "project_save", "project_save_audit"]) {
  offlineSchemas[name] = {
    description: name === "project_save" ? "Save the pinned writable project with a daemon-enforced engineering metadata audit. Unexpected changes return failure and lock subsequent writes." : "Inspect the pinned solution's Git changes, save preview or last save audit. No engineering file writes.",
    inputSchema: z.object({}).strict(),
    annotations: { readOnlyHint: name !== "project_save", destructiveHint: false, openWorldHint: false },
  };
}
offlineSchemas.plc_library = {
  description: "Inspect direct Library Manager references, resolution source and versions for the pinned project.",
  inputSchema: z.object({ action: z.literal("list_references") }).strict(),
  annotations: { readOnlyHint: true, openWorldHint: false },
};
offlineSchemas.project_export_library = {
  description: "Export the saved NexPlcLibraries project into a new temporary directory without installing. Save again after export.",
  inputSchema: z.object({}).strict(),
  annotations: { readOnlyHint: false, destructiveHint: false, openWorldHint: false },
};
const rootId = z.string().regex(/^[A-Za-z_][A-Za-z0-9_]*$/);
for (const name of ["tc_tree", "plc_pou", "plc_library", "project_changes", "project_save_preview",
  "project_save", "project_save_audit", "xae_build", "project_export_library"]) {
  const schema = offlineSchemas[name];
  schema.inputSchema = schema.inputSchema.extend({
    rootId: process.env.TE1000_ROOT_MANIFEST ? rootId : rootId.optional(),
  });
}
const read = { readOnlyHint: true, destructiveHint: false, openWorldHint: false };
offlineSchemas.xae_probe = {
  description: "Identify an already connected managed XAE session without starting or attaching.",
  inputSchema: z.object({}).strict(), annotations: read,
};
offlineSchemas.xae_inspect = {
  description: "Inspect the pinned, already connected session. Optional evidenceB2 schemaVersion 1 separates source, observation time and unavailable fields. PARTIAL does not prove a complete dependency graph.",
  inputSchema: z.object({ sessionRef: z.string().min(1).max(128), rootId,
    section: z.enum(["environment", "projects", "references", "dependencies"]) }).strict(),
  annotations: read,
};
offlineSchemas.project_create_library = {
  description: "Preview an absent, startup-pinned Empty PLC Template root. Create once with the returned previewHash. Never retries or saves. Follow with project_save_preview, project_save, project_save_audit.",
  inputSchema: z.object({
    rootId: z.enum(["NexPlc_Core", "NexPlc_Components", "NexPlc_Process", "NexPlc_Simulation"]),
    action: z.enum(["preview", "create"]), expectedHash: z.literal("absent"),
    previewHash: z.string().regex(/^[a-f0-9]{64}$/).length(64).optional(),
  }).strict().refine(p => (p.action === "create") === (p.previewHash !== undefined)),
  annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false, openWorldHint: false },
};
offlineSchemas.library_capabilities = {
  description: "Read this NexPlc root's pinned permissions, supported methods, parameter sequence and evidence gaps without connecting to XAE.",
  inputSchema: z.object({rootId}).strict(), annotations: read,
};
offlineSchemas.project_library_info = {
  description: "Preview/apply fixed NexPlc identity on an explicitly authorized ProjectInfo target. Use xae_inspect projects live.hash. Preview before apply. Verify readback and save audit. No arbitrary XML or implicit save.",
  inputSchema: z.object({rootId, action: z.enum(["preview", "apply"]), expectedHash: z.string().regex(/^[a-f0-9]{64}$/).length(64)}).strict(),
  annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false, openWorldHint: false },
};
module.exports = { offlineSchemas };
