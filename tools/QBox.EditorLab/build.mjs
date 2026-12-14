import {build} from 'esbuild'
import {readFileSync, writeFileSync, mkdirSync, copyFileSync, readdirSync, existsSync} from 'node:fs'
import {dirname} from 'node:path'

mkdirSync('www/assets', {recursive:true})
const read = path => readFileSync(path, 'utf8')
const write = (file, value) => writeFileSync('www/' + file, value)
const page = (head, body) => '<!doctype html><html lang="zh"><head><meta charset="utf-8">'+
  '<script src="init.js"></script>'+head+'</head><body><div id="editor"></div>'+body+'</body></html>'
write('init.js', `window.addEventListener('error',e=>window.failure=e.message);
window.addEventListener('unhandledrejection',e=>window.failure=String(e.reason));`)
const packages = new Set(['vditor'])
for(const name of ['milkdown','tiptap']){
  const {metafile} = await build({entryPoints:[name+'.js'],bundle:true,minify:true,metafile:true,
    outfile:'www/'+name+'.js',legalComments:'inline',target:'es2022'})
  for(const file of Object.keys(metafile.inputs)){
    if (!file.startsWith('node_modules/')) continue
    let dir = dirname(file)
    while(dir.includes('/') && !existsSync(dir+'/package.json')) dir=dirname(dir)
    while(dir.includes('/') && !JSON.parse(read(dir+'/package.json')).name) dir=dirname(dir)
    packages.add(dir.slice('node_modules/'.length))
  }
  write(name+'.html', page(`<style>body{margin:18px;color:#302822;font:15px/1.7 "Microsoft YaHei UI"}
    .ProseMirror {outline:none; min-height:85vh; white-space:pre-wrap;overflow-wrap:anywhere}
    p{margin:4px 0} img{max-width:100%} pre{background:#f8f6f3;padding:12px} td,th{border:1px solid #aaa}</style>`,
    '<script src="'+name+'.js"></script>'))
}
// 只加载基础编辑功能，数学、图表和联网上传不在此次对照范围。
for(const file of ['index.min.js','index.css','js/lute/lute.min.js','js/icons/ant.js','js/i18n/zh_CN.js']){
  const path='dist/'+file
  mkdirSync('www/'+dirname(path),{recursive:true})
  copyFileSync('node_modules/vditor/'+path,'www/'+path)
}
write('vditor.html',page('<link rel="stylesheet" href="dist/index.css"><style>body{margin:0}.vditor-toolbar{display:none!important}</style>',
  '<script src="dist/index.min.js"></script><script src="vditor.js"></script>'))
copyFileSync('vditor.js','www/vditor.js')
// 将探针放在原有闭包内，读取 1.3.29 实际的序列化和排版命令，不重写对照组算法。
const source = read('../../src/QBox.Desktop/Notes/NoteEditorHtml.cs').replaceAll('\r','')
const html = source.split('Document = """\n')[1].split('\n""";')[0]
const anchor = "post({ type: 'ready' });"
if(!html.includes(anchor)) throw Error('找不到原编辑器就绪位置')
write('qbox.html',html.replace('<head>','<head><script src="init.js"></script>').replace(anchor,`
  window.lab = {
    set: markdown => window.chrome.webview.dispatchEvent(new MessageEvent('message',{data:{type:'setMarkdown',markdown,documentId:1}})),
    end: () => {wysiwyg.focus();placeCaretAtEnd(wysiwyg);reportHeight()},
    get: getMarkdown, list:()=>executeCommand('ordered')
  };`))
// 测试图为本地生成的几何图案，四组使用同一份相对路径。
write('assets/demo.svg','<svg xmlns="http://www.w3.org/2000/svg" width="146" height="64"><rect width="146" height="64" rx="8" fill="#f6e4d9"/><circle cx="32" cy="32" r="18" fill="#aa492a"/><path fill="#6c8179" d="M65 48l30-35 32 35z"/></svg>')
const notices = []
for(const name of [...packages].sort()){
  const path='node_modules/'+name
  const meta=JSON.parse(read(path+'/package.json'))
  const file=readdirSync(path).find(f=>/^licen[cs]e(\.md|\.txt)?$/i.test(f))
  notices.push(meta.name+' '+meta.version+' '+meta.license+'\n'+(file?read(path+'/'+file):JSON.stringify(meta.author)||''))
}
write('NOTICES.txt',notices.join('\n\n'))
