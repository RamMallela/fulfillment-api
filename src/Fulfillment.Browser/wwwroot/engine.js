// Connects the page to the C# lab. By default that's the engine compiled to WebAssembly, running in this
// tab. With ?engine=http it's the same lab served by tools/Fulfillment.DevHost, for working on the page
// without a WebAssembly build. Both return the same JSON.

export async function connect() {
  if (new URLSearchParams(location.search).get("engine") === "http") {
    const call = async (method, ...args) => {
      const res = await fetch(`lab/${method}`, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(args) });
      if (!res.ok) throw new Error(`${method}: HTTP ${res.status}`);
      return res.json();
    };
    return { kind: "Local dev host (C# over HTTP)", call };
  }
  const { dotnet } = await import("./_framework/dotnet.js");
  const runtime = await dotnet.create();
  const exports = await runtime.getAssemblyExports(runtime.getConfig().mainAssemblyName);
  const lab = exports.Fulfillment.Browser.LabExports;
  return {
    kind: "C# on .NET 10, in WebAssembly",
    call: async (method, ...args) => JSON.parse(await lab[method](...args)),
  };
}
