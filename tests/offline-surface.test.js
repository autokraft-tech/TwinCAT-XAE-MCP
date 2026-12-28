"use strict";
const assert = require("node:assert/strict");
const { McpClient } = require("./mcp-client");

(async () => {
  const client = new McpClient({ TE1000_WRITE_SOLUTION_PATH: "surface-only-fixture" });
  const readonly = new McpClient({ TE1000_WRITE_SOLUTION_PATH: "" });
  try {
    await client.initialize();
    await readonly.initialize();
    const readonlyTools = await readonly.request("tools/list");
    assert.deepEqual(readonlyTools.result.tools.map(t => t.name).sort(), ["plc_library", "plc_pou", "tc_tree", "xae", "xae_build"]);
    const listed = await client.request("tools/list");
    assert.deepEqual(listed.result.tools.map(t => t.name).sort(), ["plc_library", "plc_pou", "project_changes", "project_save", "project_save_audit", "project_save_preview", "tc_tree", "xae", "xae_build"]);
    const library = new McpClient({ TE1000_PROJECT_NAME: "NexPlcLibraries", TE1000_WRITE_SOLUTION_PATH: "surface-only-fixture" });
    try {
      await library.initialize();
      const tools = (await library.request("tools/list")).result.tools;
      assert.equal(tools.length, 10);
      assert.ok(tools.some(t => t.name === "project_export_library"));
      const denied = await library.request("tools/call", {name:"project_export_library", arguments:{install:true}});
      assert.ok(denied.error || denied.result?.isError);
    } finally { library.close(); }
    for (const [name, args] of [
      ["plc_library", { action: "install_library" }],
      ["plc_library", { action: "list_references", referencesPath: "TIPC^Other" }],
      ["xae_command", { confirm: "ALLOW_XAE_COMMAND_EXEC", commandName: "TwinCAT.ActivateConfiguration" }],
      ["plc_download", { confirm: "ALLOW_PLC_DOWNLOAD" }],
      ["plc_pou", { action: "delete", path: "TIPC^MainPLC", confirm: "ALLOW_TWINCAT_DELETE" }],
      ["tc_tree", { action: "set_xml", path: "TIPC", xml: "<x/>" }],
      ["xae", { action: "dialog_resolve", button: "OK" }],
      ["xae_build", { action: "rebuild" }],
      ["plc_pou", { action: "create", parent: "TIPC^MainPLC^MainPLC项目^01_DUTs", name: "T_Forbidden", subType: 623, expectedHash: "absent" }],
    ]) {
      const response = await client.request("tools/call", { name, arguments: args }, 10000);
      assert.ok(response.error || response.result?.isError, `${name} ${args.action || ""} must be rejected before COM`);
    }
    console.log("offline MCP surface checks passed (5 production / 9 development tools; 10 forbidden calls rejected including ALIAS)");
  } finally { client.close(); readonly.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
