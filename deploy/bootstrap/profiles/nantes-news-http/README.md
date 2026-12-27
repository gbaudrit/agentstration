# Nantes news via direct HTTP

Enroll the Ollama extension and make the configured model available in local Ollama.
The profile defaults to `qwen3:1.7b` and uses the same optional
`Agentstration:Bootstrap:Parameters:NantesOllamaModel` override as `rss-2-0-complete`.
It requests a 32,768-token Ollama context for the raw feed.

In **System > Bootstrap profiles**, preview and apply `nantes-news-http` to the
Instance. With a Microsoft Agent Framework Worker running, open
`nantes-news-http` and ask for the latest news from Nantes. Run the same request
again to produce a separate execution and another live HTTP response.
Enable tool response capture in the Agent runner for both executions if you want
to compare their recorded responses. The capture uses the instance's
`Agentstration:ToolExecution:MaximumResponseLength` setting, which defaults to
65,536 characters independently of the HTTP response limit.

The agent passes the French Google News RSS URL for `Nantes when:1d` to the
standard `http.get` Tool. The Tool returns the UTF-8 body verbatim in `content`
with its `mediaType`, within a 512 KiB response limit. The agent interprets the
feed directly. The profile creates its model provider, model profile, and agent,
and can be applied independently of `rss-2-0-complete`.
