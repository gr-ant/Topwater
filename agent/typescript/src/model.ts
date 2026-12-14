import type { Entry, Model } from './agent.js';

/** A tool call's arguments. Some models put JSON inside JSON; what isn't JSON stays text, and the engine refuses it. */
export function argumentsOf(text: unknown): unknown {
  let value = text || '{}';
  try { for (let i = 0; i < 2 && typeof value === 'string'; i++) value = JSON.parse(value); } catch { /* the engine tells the model */ }
  return value;
}

/** A request's messages in the chat completions format. */
export const chatMessages = (system: string, log: readonly Entry[]) => [{ role: 'system', content: system }, ...log.map(e =>
  e.role === 'tool' ? { role: 'tool', tool_call_id: e.call, content: e.text }
    : e.role === 'assistant' && e.calls ? { role: 'assistant', content: e.text, tool_calls: e.calls.map(c => ({ id: c.id, type: 'function', function: { name: c.name, arguments: JSON.stringify(c.input ?? {}) } })) }
      : { role: e.role, content: e.text })];
export const chatTools = (tools: { name: string; description: string; parameters: object }[]) => tools.map(t => ({ type: 'function', function: t }));

/** What a chat completions answer says. */
export function chatReply(answer: any): { text: string; calls: { name: string; input: unknown }[]; tokens?: number } {
  const message = answer?.choices?.[0]?.message;
  if (!message) throw new Error('it gave no answer');
  return {
    text: typeof message.content === 'string' ? message.content : '',
    calls: (message.tool_calls ?? []).map((c: any) => ({ name: String(c?.function?.name), input: argumentsOf(c?.function?.arguments) })),
    ...Number.isFinite(answer.usage?.total_tokens) && { tokens: answer.usage.total_tokens },
  };
}

/** Any service with the chat completions API: OpenAI, OpenRouter, Ollama, Cloudflare Workers AI and many more. `url`: up to and without `/chat/completions`. */
export function chatCompletions({ url, key, fetch: send = fetch }: { url: string; key?: string; fetch?: typeof fetch }): Model {
  return async ({ model, system, log, tools, maxTokens, temperature, signal }) => {
    const response = await send(`${url.replace(/\/$/, '')}/chat/completions`, {
      method: 'POST', signal, redirect: 'error', headers: { 'content-type': 'application/json', ...key && { authorization: `Bearer ${key}` } },
      body: JSON.stringify({ model, messages: chatMessages(system, log), max_tokens: maxTokens, ...temperature !== undefined && { temperature }, ...tools.length && { tools: chatTools(tools) } }),
    });
    if (!response.ok) {
      await response.body?.cancel();
      throw Object.assign(new Error(`it answered ${response.status}`), { retry: response.status >= 500 || [408, 409, 429].includes(response.status) });
    }
    return chatReply(await response.json());
  };
}
