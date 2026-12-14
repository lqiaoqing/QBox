import {Editor, preserveSourceCtx, rootCtx, defaultValueCtx, editorViewCtx, commandsCtx} from '@milkdown/kit/core'
import {commonmark, wrapInOrderedListCommand} from '@milkdown/kit/preset/commonmark'
import {gfm} from '@milkdown/kit/preset/gfm'
import {history} from '@milkdown/kit/plugin/history'
import {getMarkdown, replaceAll} from '@milkdown/kit/utils'
import {TextSelection} from '@milkdown/kit/prose/state'

async function start() {
  const editor = await Editor.make().config(ctx => {
    // 尽量保留没有改动的原始 Markdown 块，避免全文重新转义。
    ctx.set(preserveSourceCtx, true)
    ctx.set(rootCtx, '#editor')
    ctx.set(defaultValueCtx, '')
  }).use(commonmark).use(gfm).use(history).create()
  window.lab = {
    set: text => editor.action(replaceAll(text, true)),
    get: () => editor.action(getMarkdown()),
    end: () => editor.action(ctx => {
      const view = ctx.get(editorViewCtx)
      view.focus()
      view.dispatch(view.state.tr.setSelection(TextSelection.atEnd(view.state.doc)).scrollIntoView())
    }),
    list: () => editor.action(ctx => ctx.get(commandsCtx).call(wrapInOrderedListCommand.key))
  }
}
start().catch(e => window.failure = String(e))
