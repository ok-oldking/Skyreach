# External MCP servers in main chat

Speak or type a request in a main chat that has Skyreach tools. For example,

- “Connect to the MCP endpoint at https://example.invalid/mcp and show its tools.”
- “Start a stdio MCP server using C:\Tools\sample.exe with the arguments --mode stdio.”
- “Find OK-Script servers for E:\projects\sample. Let me choose the instance, then call list_skills.”
- “Show my MCP connections and permissions.” Use the connection ID to distinguish similar servers.
- “Disconnect that server”, “Reconnect it”, or “Forget that connection”.

Use the complete endpoint, including its path. User information, query strings and fragments are rejected.
Never put a credential in the conversation, an address, a command or tool arguments. Use the local
password field for a bearer token on HTTPS or loopback. Blank reuses the saved token on reconnect.
To remove a stored token, forget the connection. Windows protects the saved configuration for the
current user under the configuration directory's `mcp` folder. Plain HTTP has no transport encryption.

## What approval allows

External servers can execute code with their own privileges. PC control must be enabled for discovery,
connections and calls. Review the destination or the resolved executable, arguments and working directory
before approving. A stdio program runs immediately after this approval with normal user rights. It is
not sandboxed. Skyreach uses an executable directly, with a limited environment and no implicit shell.

After initialization check the server's self-reported identity. Approval saves the configuration for
this main conversation and permits tool discovery. Every invocation needs a separate decision on the
exact tool and arguments. Status shows the current one-call grant while the request is running. Other
conversations and project agents receive no access. Changing the model within the same conversation
keeps the conversation scope.

Disconnect blocks new calls, cancels pending calls locally, closes the HTTP session where supported
or ends the owned stdio process tree, and retains the configuration. Work already submitted may
continue elsewhere. Check it before retrying. Forget also removes the saved configuration after
confirmation. It does not revoke a token at its issuer or delete an OK-Script project's files.
Connections do not reopen automatically after an error, chat change or application restart.

## Compatibility and checks

The client supports MCP tools over Streamable HTTP (JSON and SSE) or newline-delimited stdio.
It supports anonymous access and HTTP bearer tokens. OAuth flows, legacy HTTP+SSE, resources,
prompts and server-initiated client features are outside this implementation. Only the selected
schema reaches the model. Refresh the cached list if a server changes. Responses have a 4 MiB
transport limit, a 12,000-character text limit and one optional PNG, JPEG or WebP image.

For OK-Script, select the absolute project directory. Skyreach checks per-instance
`logs/mcp/connections/<pid>-<port>.json` records against the project, process start time and
loopback listener. It reads the bearer locally again when connecting. Discover again when the
instance changes. No port scan or automatic server launch is involved.

Run the offline checks with `dotnet test Skyreach.slnx --filter "FullyQualifiedName~McpClientTests|FullyQualifiedName~ChatBaselineTests"`. They use a loopback fixture, synthetic records and a stdio test process.
