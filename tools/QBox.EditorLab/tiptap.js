import { EditorState } from '@tiptap/pm/state'
import { Editor } from '@tiptap/core'
import StarterKit from '@tiptap/starter-kit'
import { Markdown } from '@tiptap/markdown'
import Image from '@tiptap/extension-image'
import TaskList from '@tiptap/extension-task-list'
import TaskItem from '@tiptap/extension-task-item'
import { TableKit } from '@tiptap/extension-table'
import Highlight from '@tiptap/extension-highlight'

const editor = new Editor({
  element: document.querySelector('#editor'),
  extensions: [StarterKit.configure({link:{openOnClick:false}}), Markdown, Image,
    TaskList, TaskItem.configure({nested:true}), TableKit, Highlight.configure({multicolor:true})]
})
window.lab = {
  set: text => {
    editor.commands.setContent(text,{contentType:'markdown'})
    // Tiptap 默认将 setContent 纳入撤销记录，复用卡片前重建状态隔离历史。
    const {doc,plugins}=editor.state
    editor.view.updateState(EditorState.create({doc,plugins}))
  },
  get: () => editor.getMarkdown(),
  end: () => editor.commands.focus('end'),
  list: () => editor.chain().focus().toggleOrderedList().run()
}
