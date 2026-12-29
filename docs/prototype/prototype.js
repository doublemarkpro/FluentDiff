"use strict";
const $=id=>document.getElementById(id);
const text=(id,s)=>{$(id).textContent=s};
const button=(caption,title,fn)=>{
 const b=document.createElement('button');
 b.innerHTML=caption;b.title=title;b.onclick=fn;return b;
};
const icon=s=>'<i aria-hidden="true">&#x'+s+';</i>';
const flip=a=>reversed?[a[1],a[0]]:a;
const labels={all:'全部',diff:'不同',same:'相同',left:'仅左',right:'仅右',error:'异常'};
const marks={diff:'≠',same:'=',left:'−',right:'+',error:'!'};
const status=item=>reversed?({left:'right',right:'left'}[item.status]||item.status):item.status;
const byPath=path=>items.find(x=>x.path===path);
const folded=new Set();
let selected=items[0].path,filter='all',opened=null,inFile=false,reversed=false,
    activeBlock=0,only=false,spaces=false,folderY=0;
let style={mode:1,palette:0,density:1},saved={...style};
const system=matchMedia('(prefers-color-scheme:dark)');
function theme(){
 const dark=style.mode===2||(style.mode===0&&system.matches),idx=dark?3:2;
 const scheme=colors[style.palette],palette=scheme[idx].split(' '),body=document.body;
 body.classList.toggle('dark',dark);
 ['frame','input','head','paper','end','ink','muted','accent'].forEach((v,i)=>body.style.setProperty('--'+v,'#'+palette[i]));
 body.style.setProperty('--stripe','color-mix(in srgb,var(--end) '+scheme[1]*100/3+'%,var(--paper))');
 body.style.setProperty('--row',[26,32,40][style.density]+'px');
 text('color','#'+palette[7]);
 for(const [container,key,names] of [['modes','mode',['跟随系统','浅色','深色']],['density','density',['紧凑','标准','宽松']],['swatches','palette',colors.map(c=>c[0])]]){
  const box=$(container);box.replaceChildren();
  names.forEach((name,i)=>{
   const b=button(key==='palette'?'<span></span>'+name:name,name,()=>{style[key]=i;theme();box.children[i].focus()});
   b.setAttribute('aria-pressed',style[key]===i);
   if(key==='palette'){
    const c=colors[i][idx].split(' ');
    b.style.setProperty('--swatch','#'+c[4]);b.style.setProperty('--chip','#'+c[7]);
   }
   box.append(b);
  });
 }
}
function updateChrome(){
 const paths=flip(roots).map(p=>p+(inFile?'\\'+opened.path.replaceAll('/','\\'):''));
 for(const [i,id] of ['leftPath','rightPath'].entries()){
   const missing=inFile&&!flip(opened.sizes)[i];
   const value=missing?'此侧不存在':paths[i];
   $(id).innerHTML='<b>'+(i?'右':'左')+'</b><span>'+value+'</span>'+icon('e8b7');
   $(id).title=value+' · 选择比较示例';
 }
 const folder=button(icon('e8b7')+' Sensor','返回目录',()=>directory());
 folder.setAttribute('aria-pressed',!inFile);$('tabs').replaceChildren(folder);
 if(opened){
  const f=button(icon('e8a5')+opened.name,opened.path,()=>{if(!inFile)openFile(opened.path)});
  f.setAttribute('aria-pressed',inFile);$('tabs').append(f);
 }
 for(const id of ['folders','dirBar','options'])$(id).hidden=inFile;
 for(const id of ['files','textBar','pager'])$(id).hidden=!inFile;
}
function visible(){
 const match=$('search').value.trim().toLowerCase().replaceAll('\\','/');
 return items.filter(x=>(!$('hide').checked||x.group!=='Objects')&&x.path.toLowerCase().includes(match));
}
function directory(){
 inFile=false;updateChrome();renderTree();$('tree').scrollTop=folderY;
 $('tree').querySelector('[aria-selected=true]')?.focus({preventScroll:true});
}
function select(path,focus=false){
 selected=path;
 for(const row of $('tree').querySelectorAll('.row')){
  const hit=row.dataset.key===path;
  row.setAttribute('aria-selected',hit);
  row.tabIndex=hit?0:-1;
  if(hit&&focus){row.focus({preventScroll:true});row.scrollIntoView({block:'nearest'})}
 }
 const item=byPath(path);
 let msg=item?item.path.replaceAll('/','\\')+'　·　'+item.note:path?'文件夹　'+path:'没有匹配的文件';
 if(reversed&&item?.status==='error')msg='build.log　·　右侧文件无法读取，无法判定内容是否相同';
 $('open').disabled=!path||item?.status==='error';
 text('detail',msg);$('detail').title=msg;
 text('open',!path?'查看差异':!item?(folded.has(path)?'展开目录':'折叠目录'):item.status==='error'?'不可预览':item.status==='diff'?'查看差异':'查看文件');
}
function activate(key){
 if(!key)return;
 if(byPath(key))openFile(key);
 else{folded.has(key)?folded.delete(key):folded.add(key);renderTree();select(key,true)}
}
function renderTree(){
 const list=visible();$('dirBar').replaceChildren();
 for(const key of ['all','diff','left','right','same','error']){
  const n=list.filter(x=>key==='all'||status(x)===key).length;
  const b=button(labels[key]+' <em>'+n+'</em>',labels[key],()=>{filter=key;renderTree()});
  b.setAttribute('aria-pressed',filter===key);$('dirBar').append(b);
 }
 const rows=list.filter(x=>filter==='all'||status(x)===filter);
 const tree=$('tree'),groups=new Set();tree.replaceChildren();
 const makeRow=(key,content,kind,level)=>{
  const r=document.createElement('div');
  r.dataset.key=key;r.dataset.state=kind;r.className='row cols';
  r.innerHTML=content;r.setAttribute('role','treeitem');r.setAttribute('aria-level',level);
  if(kind==='group')r.setAttribute('aria-expanded',!folded.has(key));
  r.onclick=event=>{
    select(key,true);
    if(kind==='group'&&event.target.classList.contains('arrow'))activate(key);
  };
  r.ondblclick=event=>{if(!event.target.classList.contains('arrow'))activate(key)};
  tree.append(r);
 };
 for(const item of rows){
  const {group,name,path}=item,kind=status(item);
  if(group&&!groups.has(group)){
   groups.add(group);
   const folder='<div class="half"><span class="name"><i class="arrow">&#x'+(folded.has(group)?'e76c':'e70d')+';</i><i class="dir">&#xe8b7;</i>'+group+'</span></div>';
   const count=rows.filter(x=>x.group===group).length;
   makeRow(group,folder+'<div class="middle">'+count+' 项</div>'+folder,'group',1);
  }
  if(folded.has(group))continue;
  const ext=name.split('.').at(-1);
  const sym=({h:'H',c:'C',md:'M',uvprojx:'K',map:'Σ',hex:'H',o:'01',d:'D',log:'≡'})[ext];
  const half=index=>{
   const size=flip(item.sizes)[index],date=flip(item.dates)[index];
   if(!size)return '<div class="gap" aria-label="无文件"></div>';
   return '<div class="half"><span class="name" style="padding-left:'+(group?36:14)+'px"><b class="ext '+ext+'">'+sym+'</b><span class="trunc">'+name+'</span></span><span>'+size+'</span><span>'+(size==='—'?'—':date)+'</span></div>';
  };
  makeRow(path,half(0)+'<div class="middle"><b>'+marks[kind]+'</b>'+labels[kind]+'</div>'+half(1),kind,group?2:1);
 }
 if(!tree.children.length)tree.innerHTML='<div class="empty">没有匹配的文件。试试其他状态或路径。</div>';
 const keys=Array.from(tree.querySelectorAll('.row'),r=>r.dataset.key);
 select(keys.includes(selected)?selected:(keys.find(byPath)||keys[0]||''));
 const diff=rows.filter(x=>!['same','error'].includes(x.status)).length;
 const errors=items.filter(x=>x.status==='error').length;
 text('summary','本页 '+rows.length+' 个文件　'+diff+' 项差异　全局 '+errors+' 项异常'+($('hide').checked?'　已隐藏 3 项':''));
 $('columns').style.paddingRight=(tree.offsetWidth-tree.clientWidth)+'px';
}
function openFile(path){
 const item=byPath(path);if(!item||!examples[path])return;
 if(!inFile)folderY=$('tree').scrollTop;
 opened=item;inFile=true;activeBlock=0;only=false;spaces=false;
 updateChrome();renderFile();$('lines').scrollTop=0;
}
function escapeCode(s){return s.replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;')}
function code(s){
 let html=escapeCode(s).replaceAll('«','<mark>').replaceAll('»','</mark>');
 if(s.startsWith('//'))return '<span class="comment">'+html+'</span>';
 return html.replace(/(#define|#ifndef|#endif|#include|#pragma|\b(?:int|void|return|while)\b)/g,'<span class="keyword">$1</span>');
}
let blocks=[];
function renderFile(){
 const path=opened.path,fmt=path.endsWith('.hex')?'Intel HEX':path.endsWith('.map')?'Keil MAP':path.endsWith('.o')?'原始字节':'文本';
 const enc=flip(path==='Core/config.h'?['GBK','UTF-8']:['UTF-8','UTF-8']);
 const header=flip(opened.sizes).map((size,i)=>'<div><strong>'+opened.name+'</strong><span class="spring"></span>'+(size?(fmt==='文本'?enc[i]+'　CRLF':fmt)+'　'+size:'缺失')+'</div>');
 $('fileHeader').innerHTML=header.join('');
 $('spaces').hidden=fmt!=='文本';
 $('spaces').setAttribute('aria-pressed',spaces);$('only').setAttribute('aria-pressed',only);
 const numbers=[1,1];blocks=[];
 let prevDiff=false;
 const aligned=examples[path].map((line,i)=>{
  const pair=Array.isArray(line),sides=flip(pair?line:[line,line]);
  const ignored=pair&&spaces&&sides.some(s=>s?.includes('··'));
  const changed=pair&&!ignored;
  if(changed&&!prevDiff)blocks.push({start:i,end:i});
  if(changed)blocks.at(-1).end=i;
  prevDiff=changed;
  const cols=sides.map((s,col)=>{
   if(s===null)return '<section class="gap"></section>';
   const sign=changed?(col?'+':'−'):'';
   const value=ignored?s.replace(/[«»]/g,''):s;
   const num=fmt==='文本'?numbers[col]++:'';
   return '<section class="'+(changed?(col?'plus':'minus'):'')+'"><span class="num">'+num+'</span><span class="sign">'+sign+'</span><span class="source">'+code(value)+'</span></section>';
  });
  return {pair:cols.join(''),block:changed?blocks.length-1:-1,i};
 });
 activeBlock=Math.min(activeBlock,Math.max(0,blocks.length-1));
 const lines=$('lines');lines.replaceChildren();
 for(const r of aligned){
  if(only&&r.block===-1)continue;
  const div=document.createElement('div');
  div.className='pair';div.innerHTML=r.pair;div.dataset.block=r.block;
  if(r.block>=0){
   if(r.i===blocks[r.block].start)div.classList.add('first');
   if(r.i===blocks[r.block].end)div.classList.add('last');
   div.onclick=()=>jump(r.block,false);
  }
  lines.append(div);
 }
 if(!lines.children.length)lines.innerHTML='<div class="empty">当前规则下没有差异。</div>';
 $('ruler').replaceChildren();
 blocks.forEach(({start,end},idx)=>{
  const name='差异 '+(idx+1);
  const b=button('',name,()=>jump(idx));b.setAttribute('aria-label',name);
  b.style.top=start/aligned.length*100+'%';b.style.height=(1+end-start)/aligned.length*100+'%';$('ruler').append(b);
 });
 text('summary',labels[status(opened)]+'　'+blocks.length+' 个差异块　'+(spaces?'忽略行尾空格':'原始视图'));
 jump(activeBlock,false);
}
function jump(n,scroll=true){
 if(!blocks.length)n=0;else n=Math.max(0,Math.min(n,blocks.length-1));
 activeBlock=n;
 for(const row of $('lines').querySelectorAll('.pair'))row.classList.toggle('hit',Number(row.dataset.block)===n);
 Array.from($('ruler').children).forEach((b,i)=>b.setAttribute('aria-pressed',i===n));
 text('counter',blocks.length?'第 '+(n+1)+' / '+blocks.length+' 处':'0 处差异');
 let note=opened.note;
 if(opened.path.endsWith('.map'))note=reversed?'Flash −320 B　RAM −64 B':'Flash +320 B　RAM +64 B';
 if(opened.path.endsWith('.hex'))note='按地址对齐 · 仅展示两个区间';
 if(opened.path==='Core/config.h'){
  const arrow=(a,b)=>flip([a,b]).join(' → ');
  note=['采样周期　'+arrow(500,200)+' ms　　　滤波窗口　'+arrow(8,16),
    reversed?'移除 USE_DMA':'新增 USE_DMA','超时时间　'+arrow(1000,1500)+' ms','行尾空格　'+arrow(2,0)+' 个　·　用圆点标记空格'][n];
 }
 text('compareNote',note);
 $('prev').disabled=n===0;$('next').disabled=n>=blocks.length-1;
 if(scroll)$('lines').querySelector('.hit')?.scrollIntoView({block:'center'});
}
function step(dir,diffs){
 if(inFile){jump(activeBlock+dir);return}
 const nodes=Array.from($('tree').querySelectorAll('.row'));
 let index=nodes.findIndex(x=>x.dataset.key===selected)+dir;
 while(nodes[index]){
  const x=nodes[index];
  if(!diffs||['left','right','diff'].includes(x.dataset.state)){select(x.dataset.key,true);return}
  index+=dir;
 }
}
const column='<div class="half"><span>名称</span><span>大小</span><span>修改日期</span></div>';
$('columns').innerHTML=column+'<div class="middle">比较结果</div>'+column;
$('swap').onclick=()=>{
 reversed=!reversed;
 if(!inFile&&['left','right'].includes(filter))filter=filter==='left'?'right':'left';
 updateChrome();inFile?renderFile():renderTree();
};
$('only').onclick=()=>{only=!only;renderFile();jump(activeBlock)};
$('spaces').onclick=()=>{spaces=!spaces;renderFile()};
$('next').onclick=()=>jump(activeBlock+1);$('prev').onclick=()=>jump(activeBlock-1);
$('back').onclick=directory;
$('open').onclick=()=>activate(selected);
$('tree').addEventListener('scroll',()=>{if(!inFile)folderY=$('tree').scrollTop});
$('hide').onchange=renderTree;$('search').oninput=renderTree;
$('tree').onkeydown=e=>{
 if(e.key==='Enter'){e.preventDefault();activate(selected)}
 else if(!e.altKey&&['ArrowDown','ArrowUp'].includes(e.key)){
  e.preventDefault();step(e.key==='ArrowDown'?1:-1,false);
 }
};
for(const [name,subtitle,path] of [
 ['目录比较','Sensor_v1.8 ↔ Sensor_v1.9　·　Keil 工程',''],
 ['文本比较','config.h　·　中文编码与词级高亮','Core/config.h'],
 ['固件比较','Sensor.hex　·　按地址对齐','Release/Sensor.hex'],
 ['内存比较','Sensor.map　·　Flash 与 RAM','Release/Sensor.map']
]){
 $('examples').append(button('<strong>'+name+'</strong><span>'+subtitle+'</span>',name,()=>{
   $('choose').close();filter='all';$('search').value='';$('hide').checked=true;folded.clear();
   folderY=0;selected=path||items[0].path;opened=null;reversed=false;directory();if(path)openFile(path);
 }));
}
for(const id of ['home','leftPath','rightPath'])$(id).onclick=()=>$('choose').showModal();
$('help').onclick=()=>$('keys').showModal();
$('prefs').onclick=()=>{saved={...style};$('settings').showModal()};
$('save').onclick=()=>{saved={...style};$('settings').close()};
$('settings').onclose=()=>{style={...saved};theme()};
$('reset').onclick=()=>{style={mode:0,palette:0,density:1};theme()};
for(const b of document.querySelectorAll('.close'))b.onclick=()=>b.closest('dialog').close();
document.addEventListener('keydown',e=>{
 if(document.querySelector('dialog[open]'))return;
 const key=e.key.toLowerCase();
 if(e.ctrlKey&&key===',')$('prefs').click();
 else if(e.ctrlKey&&key==='n')$('home').click();
 else if(e.ctrlKey&&e.shiftKey&&key==='s')$('swap').click();
 else if(key==='f1')$('help').click();
 else if(key==='escape'&&inFile)directory();
 else if(!inFile&&e.ctrlKey&&key==='f'){$('search').focus();$('search').select()}
 else if(key==='f8'||(e.altKey&&key==='arrowdown'))step(1,true);
 else if(key==='f7'||(e.altKey&&key==='arrowup'))step(-1,true);
 else return;
 e.preventDefault();
});
system.addEventListener('change',theme);
theme();directory();
