const editor = new Vditor('editor',{
  cdn:location.origin, lang:'zh_CN', icon:'ant',mode:'wysiwyg',height:'100vh',
  toolbar:['ordered-list','undo','redo'], cache:{enable:false}, counter:{enable:false},
  preview:{hljs:{enable:false}}, resize:{enable:false},
  after(){
    window.lab={
      set: text => editor.setValue(text,true),
      get: () => editor.getValue(),
      end: () => {
        editor.focus()
        const root=document.querySelector('.vditor-wysiwyg [contenteditable=true]')
        const range=document.createRange()
        range.selectNodeContents(root.lastElementChild || root)
        range.collapse(false)
        getSelection().removeAllRanges()
        getSelection().addRange(range)
        root.lastElementChild?.scrollIntoView({block:'nearest'})
      },
      list: () => document.querySelector('[data-type="ordered-list"]').click()
    }
  }
})
