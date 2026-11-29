using RockBot.Tools;

namespace RockBot.Agent;

/// <summary>
/// Guide for authenticated, interactive browsing through Foragent's MCP tools (#872): when to use
/// <c>browser_task</c> rather than the anonymous browser, how to pass credentials and build an
/// allowlist, and what the user sees when a login, captcha or 2FA step needs them.
/// </summary>
internal sealed class BrowserTaskSkillProvider : IToolSkillProvider
{
    public string Name => "browser-task";

    public string Summary =>
        "Logged-in and multi-step browsing through Foragent (browser_task, learn_form_schema, " +
        "execute_form_batch): credential ids, allowlists, takeover links, approvals, suspended tasks.";

    public string GetDocument() =>
        """
        # Browser Tasks Guide (Foragent)

        Read this before you call Foragent's `browser_task`, `learn_form_schema` or
        `execute_form_batch`. They drive a real browser that can be signed in to sites
        and can post, submit and buy. Treat every call as an action in the user's name.

        If no MCP server offers `browser_task` (check `mcp_list_services`), none of this
        applies: say you can't do logged-in browsing here.


        ## Which Tool

        - **Reading a public page** (no login, nothing to click through): `web_browse`,
          or `render_screenshot` to see it. Cheaper and needs no approval.
        - **A login-gated site, a multi-step interaction, or posting anything**:
          `browser_task`, with a plain-language `task` that says what done looks like.
        - **Filling the same form many times** (a batch of entries): `learn_form_schema`
          first, show the user the fields it found and the rows you will submit, then
          `execute_form_batch` once they agree.


        ## Credentials

        - Read `foragent://credentials` with `mcp_read_resource` before you pass a
          `credentialId`. It lists ids and kinds only, never secrets.
        - Pass the id. Never put a username, password, code or cookie in `task` or any
          other argument.
        - If no listed credential fits the site, tell the user there is no credential
          configured for it. Do not guess an id and do not ask for the password.


        ## Allowlist

        Build `allowedHosts` from the request:

        - the site's host (`www.linkedin.com`);
        - its sign-in or CDN hosts when the flow needs them, as `*.host`
          (`*.linkedin.com`, `*.licdn.com`).

        Never pass `*` unless the user asked for any site. A task that needs a host you
        left out fails safely; add the host and call again.


        ## When the User Has to Step In

        A login, captcha or 2FA step can need the user. Foragent then asks for a
        takeover: the user gets an **Open** link in their chat (or in Background tasks
        for a scheduled run) and finishes the step in Foragent's browser themselves.

        - Tell the user in one sentence that a link is waiting for them and why.
        - You never see the link. Do not invent one or describe where it goes.
        - Never ask for the password, code or answer in chat.


        ## Approvals

        RockBot's action gate approves the intent ("post this to LinkedIn"). Foragent
        separately asks the user to confirm the concrete post or submission before it
        clicks. Both are expected. A run with no user present (scheduled, patrol)
        can't answer Foragent's confirmation, so it comes back `rejected` with nothing
        done: say so and offer to do it when the user is here.


        ## Suspended Tasks

        A task whose takeover or confirmation wasn't finished in time comes back with
        `status: suspended` and a `sessionRef`. Nothing more has happened. When the
        user is ready, call `browser_task` again with that `sessionRef` (and the same
        task) to pick up where it stopped. Don't start a fresh task for it.


        ## Common Pitfalls

        - Using `browser_task` to read a public page `web_browse` could read
        - Passing a secret instead of a `credentialId`
        - `allowedHosts: ["*"]` when the user named one site
        - Asking the user for a password or code in chat after a takeover link
        - Starting over instead of resuming a `suspended` task with its `sessionRef`
        """;
}
