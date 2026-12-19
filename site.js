const orbit=document.querySelector('.orbit'),stars=orbit.querySelector('.stars');
const globe=orbit.querySelector('.globe'),local=orbit.querySelector('.local'),spark=orbit.querySelector('.spark');
const lead=orbit.querySelector('.lead'),title=lead.querySelector('h1');
const network=routesFor(orbit.querySelector('.sky'));

const spaceScene=createSpace(stars);
let visible=true,frame,ready=false,elapsed=0,last=null;

const sat=x=>Math.min(1,Math.max(0,x));
const smooth=x=>sat(x)**2*(3-2*sat(x));
const flights=[];
const total=4450;
const tracer=orbit.querySelector('.trace'),pen=tracer.getContext('2d');
let track=null,trailCleared=true;
function drawTrace(ms){
 if(ms<1540||ms>=3950){
  if(!trailCleared)pen.clearRect(0,0,tracer.width,tracer.height);
  trailCleared=true;return;
 }
 const {startX,startY,x,y,zx,zy,bend,end}=track;
 const k=smooth((ms-1650)/1050),move=smooth((ms-1120)/2060);
 const ox=startX+(x-startX)*move,oy=startY+(y-startY)*move;
 const arc=u=>[ox+(zx-ox)*u-4*u*(1-u)*bend[0],oy+(zy-oy)*u-4*u*(1-u)*bend[1]];
 const [px,py]=arc(k);
 pen.clearRect(0,0,tracer.width,tracer.height);trailCleared=false;
 pen.save();
 const tail=smooth((ms-1970)/1170);
 if(k>tail){
  const [sx,sy]=arc(tail);
  const grad=pen.createLinearGradient(sx,sy,px,py);
  grad.addColorStop(0,'#ff726000');grad.addColorStop(.62,'#ff987590');grad.addColorStop(1,'#ffe1b9');
  pen.globalAlpha=smooth((ms-1650)/300)*(1-smooth((ms-2490)/440));
  pen.strokeStyle=grad;pen.lineWidth=1.35;
  pen.beginPath();
  for(let j=0;j<=64;j++)pen.lineTo(...arc(tail+(k-tail)*j/64));
  pen.stroke();
 }
 const sweep=smooth((ms-2650)/1300),cx=px+(end-zx)*sweep;
 const radius=26+54*smooth((ms-2050)/700);
 pen.globalAlpha=smooth((ms-1540)/420)*(1-smooth((ms-2430)/1470));
 const spot=pen.createRadialGradient(cx,py,0,cx,py,radius);
 spot.addColorStop(0,'#ffc196ba');spot.addColorStop(.22,'#ff746357');spot.addColorStop(1,'#ef507a00');
 pen.fillStyle=spot;pen.fillRect(cx-radius,py-radius,radius*2,radius*2);
 pen.globalAlpha*=1-smooth((ms-2480)/240);
 pen.fillStyle='#fff9ee';pen.beginPath();pen.arc(px,py,2.35,0,Math.PI*2);pen.fill();
 pen.restore();
}
function appear(el,start,duration,dy){
 const hidden={opacity:0,transform:'translate3d(0,'+dy+'px,0)'};
 const shown={opacity:1,transform:'translate3d(0,0,0)'};
 flight(el,[{...hidden,offset:0},{...hidden,offset:start/total,easing:'cubic-bezier(.32,0,.18,1)'},{...shown,offset:(start+duration)/total},{...shown,offset:1}]);
}

function flight(el,frames){
 const a=el.animate(frames,{duration:total,fill:'both'});
 a.pause();flights.push(a);
}
function setup(){
 for(const a of flights)a.cancel();
 flights.length=0;
 const w=orbit.clientWidth,h=orbit.clientHeight,mobile=w<=900;
 const K=Math.max(1,Math.min(w/1600,h/950,2.4));
 document.documentElement.style.setProperty('--hero-size',K);
 const leadY=lead.offsetTop-(mobile?0:lead.offsetHeight/2);
 const space=h-leadY-lead.offsetHeight;
 const R=mobile?Math.min(w*.391,space*.407,300):Math.min(w*.208,(h-79*K)*.391,324*K);
 const X=mobile?w/2:w/2+Math.min(w*.244,311*K);
 const Y=mobile?h-space*.5:79*K+(h-79*K)*.485;
 const [a,b]=network.origin;
 const x=X+R*a,y=Y+R*b;
 const startX=w/2,startY=Math.min(h,innerHeight)*.49;
 const distance=Math.max(w,h);
 globe.style.width=globe.style.height=R*2+'px';
 globe.style.transformOrigin=(1+a)*R+'px '+(1+b)*R+'px';
 globe.style.left=X-R+'px';globe.style.top=Y-R+'px';
 network.size(R);
 spaceScene.resize(w,h);
 const left=lead.offsetLeft+title.offsetLeft,mark=title.querySelector('img');
 const dp=Math.min(2,devicePixelRatio,Math.sqrt(8400000/(w*h)));
 tracer.width=w*dp;tracer.height=h*dp;pen.setTransform(dp,0,0,dp,0,0);
 track={startX,startY,x,y,zx:left+mark.offsetWidth*.48,zy:leadY+title.offsetTop+mark.offsetTop+mark.offsetHeight*.52,
   bend:mobile?[Math.min(w*.2,112),14]:[0,Math.min(h*.19,152)],end:left+title.offsetWidth};
 const planet=[],detail=[],flare=[];
 // Sample the same continuous trajectory for the regional and global maps.
 // The compositor interpolates between these poses at the display refresh rate.
 for(let i=0;i<=178;i++){
  const offset=i/178,t=offset*total;
  const zoom=smooth(t/3300),move=smooth((t-1120)/2060);
  const radius=R*(distance*12/R)**(1-zoom);
  const ox=startX+(x-startX)*move,oy=startY+(y-startY)*move;
  const angle=-17*(1-zoom);
  const mix=smooth((zoom-.21)/.17);
  planet.push({offset,opacity:smooth((zoom-.135)/.09),transform:'translate3d('+(ox-x)+'px,'+(oy-y)+'px,0) rotate('+angle+'deg) scale('+Math.min(radius,7.5*distance)/R+')'});
  detail.push({offset,opacity:1-mix,transform:'translate3d('+(ox-768)+'px,'+(oy-768)+'px,0) rotate('+angle+'deg) scale('+radius/5500+')'});
  const flash=.52*Math.exp(-(((t-1660)/470)**2));
  flare.push({offset,opacity:flash,transform:'translate3d('+ox+'px,'+oy+'px,0) scale('+(.14+flash)+')'});
 }
 flight(globe,planet);flight(local,detail);flight(spark,flare);
 flight(stars,[{transform:'scale(1.28)',opacity:0},{transform:'scale(1)',opacity:1}]);
 appear(mark,2360,820,0);
 title.querySelectorAll('b').forEach((letter,i)=>appear(letter,2510+i*83,820,6));
 [...lead.children].slice(1).forEach((el,i)=>appear(el,3070+150*i,850,i===2?14:9));
}
function tick(now){
 if(last!==null)elapsed+=now-last;
 last=now;
 spaceScene.tick(elapsed);
 if(elapsed>=total&&flights.length){
  for(const f of flights)f.cancel();
  flights.length=0;
 }
 drawTrace(elapsed);
 if(elapsed>=4080)network.paint((elapsed-4080)/1000);
 frame=requestAnimationFrame(tick);
}
function sync(){
 cancelAnimationFrame(frame);last=null;
 const run=visible&&!document.hidden;

 if(!ready)return;
 spaceScene.sync(run);
 for(const f of flights){
  f.currentTime=Math.min(elapsed,total);
  if(run&&elapsed<total)f.play();else f.pause();
 }
 if(elapsed>=total){
  for(const f of flights)f.cancel();
  flights.length=0;
 }
 drawTrace(elapsed);network.paint((elapsed-4080)/1000);
 if(run)frame=requestAnimationFrame(tick);
}
{
 orbit.classList.add('launch');
 const w=orbit.clientWidth,h=orbit.clientHeight;
 local.style.transform='translate3d('+(w/2-768)+'px,'+(Math.min(h,innerHeight)*.49-768)+'px,0) rotate(-17deg) scale('+Math.max(w,h)*12/5500+')';
}
let resizeId;
window.addEventListener('resize',()=>{
 cancelAnimationFrame(resizeId);resizeId=requestAnimationFrame(()=>{if(ready){setup();sync()}});
});

document.addEventListener('visibilitychange',sync);
if('IntersectionObserver' in window)new IntersectionObserver(([entry])=>{visible=entry.intersectionRatio>.001;sync()},{threshold:.001}).observe(orbit);
const images=[local,globe.querySelector('img')];
const loaded=Promise.all([...images.map(img=>img.decode()),document.fonts.ready]).then(()=>true,()=>false);
Promise.race([loaded,new Promise(resolve=>setTimeout(()=>resolve(false),1500))]).then(ok=>{
 ready=true;
 if(!ok||images.some(img=>!img.naturalWidth))elapsed=7000;
 local.style.transform='';orbit.classList.remove('launch');setup();sync();
});
sync();

const tour=document.querySelector('#tour'),stage=tour.querySelector('.stage');
const showcase=tour.querySelector('.showcase'),screenBox=tour.querySelector('.screen');
const story=tour.querySelector('.story'),detail=tour.querySelector('.focus');
const tabs=[...tour.querySelectorAll('.tabs button')],frames=[...tour.querySelectorAll('.frame')];
const copy=tour.querySelectorAll('article'),segments=tour.querySelectorAll('.track i');
const modal=document.querySelector('dialog'),root=document.documentElement;
const steps=tabs.length-1+.4;
tour.style.setProperty('--steps',steps);
const accents=['255,151,121','255,151,121','255,157,138','255,132,155','255,180,132','255,125,124'];
let index=0,step=1,pinned=false,animated=false,topOffset=0,wide=false;
let originX=0,originY=0,ratio=1,pending=false;

function closeup(on){
 showcase.classList.toggle('closeup',on);
 detail.setAttribute('aria-pressed',on);
 detail.querySelector('span').textContent=on?'Вернуть общий вид':'Показать крупнее';
 detail.querySelector('path').setAttribute('d',on?'M15 15l6 6M7 10h6':'M15 15l6 6M7 10h6M10 7v6');
}
detail.onclick=()=>closeup(!showcase.classList.contains('closeup'));
function show(n){
 if(index===n)return;
 index=n;
 closeup(false);
 tour.style.setProperty('--accent',accents[n]);
 tabs.forEach((button,i)=>{
  button.setAttribute('aria-pressed',i===n);
  frames[i].setAttribute('aria-hidden',i!==n);
  copy[i].setAttribute('aria-hidden',i!==n);
 });
}
const clamp=x=>Math.min(1,Math.max(0,x));
function paint(){
 pending=false;
 const y=tour.getBoundingClientRect().top;
 const position=-y/step;
 const n=Math.max(0,Math.min(tabs.length-1,Math.round(position)));
 if(pinned)show(n);
 const enter=pinned&&animated&&wide?clamp(1-y/Math.min(450,innerHeight*.56)):1;
 const ease=enter*enter*(3-2*enter);
 tour.style.setProperty('--enter',ease);
 story.inert=enter<.05;
 screenBox.style.setProperty('--dx',originX*(1-ease)+'px');
 screenBox.style.setProperty('--dy',originY*(1-ease)+'px');
 screenBox.style.setProperty('--scale',1+(ratio-1)*(1-ease));
 const fill=pinned?position+.55:index+1;
 segments.forEach((s,i)=>s.style.setProperty('--fill',clamp(fill-i)));
}
function queue(){if(!pending){pending=true;requestAnimationFrame(paint)}}
function measure(){
 wide=matchMedia('(min-width:941px)').matches;
 const old=pinned;
 const before=tour.getBoundingClientRect().top;
 pinned=animated && showcase.offsetHeight+36<=innerHeight && innerHeight>580;
 root.classList.toggle('pinned',pinned);
 step=Math.max(1,(tour.offsetHeight-stage.offsetHeight)/steps);
 originX=wide?(showcase.clientWidth-screenBox.offsetWidth)/2-screenBox.offsetLeft:0;
 ratio=wide?Math.min(884,showcase.clientWidth*.87)/screenBox.offsetWidth:1;
 originY=-(stage.offsetHeight-showcase.offsetHeight)/2-screenBox.offsetTop+(ratio-1)*screenBox.offsetHeight/2;
 if(old!==pinned && before<0 && before+stage.offsetHeight+(old?steps*topOffset:0)>0)
  window.scrollBy({top:before+(pinned?index*step:0),behavior:'instant'});
 topOffset=step;
 paint();
}
tabs.forEach((button,i)=>button.onclick=()=>{
 show(i);
 if(pinned){
  window.scrollBy({top:tour.getBoundingClientRect().top+i*step,behavior:'instant'});
 }
 queue();
});
window.addEventListener('scroll',queue,{passive:true});
window.addEventListener('resize',measure);
document.fonts.ready.then(measure);
animated=true;
root.classList.add('anim');
measure();

if('IntersectionObserver' in window){
 const observer=new IntersectionObserver(entries=>{
  for(const entry of entries)if(entry.isIntersecting){
   entry.target.classList.remove('waiting');
   observer.unobserve(entry.target);
  }
 },{threshold:.08});
 document.querySelectorAll('.block h2,.block li,.block details,#start>div').forEach((el,i)=>{
  if(el.matches('#start h2'))return;
  el.style.setProperty('--delay',((i%4)*55)+'ms');
  el.classList.add('reveal','waiting');
  observer.observe(el);
 });
}
document.querySelector('.shot').onclick=()=>{
 const img=modal.querySelector('img'),selected=frames[index].firstElementChild;
 img.src=selected.src;img.alt=selected.alt;
 modal.showModal();modal.scrollLeft=0;
};
modal.onclick=e=>{if(e.target.tagName!=='IMG')modal.close()};


