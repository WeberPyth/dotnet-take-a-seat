namespace SEATWEB.Views;

/// <summary>
/// GET /status 与 GET /statusDynamic 的内联模板。
///
/// 全部使用 raw string 常量，不引入任何 .html / .js 文件。
/// 占位符统一写成 __XXX__：base64 字母表为 A-Za-z0-9+/=，不含下划线，
/// 因此占位符替换绝不会误伤已注入的 base64 数据。
/// </summary>
internal static class StatusPage
{
    /// <summary>
    /// 静态快照页：座位位图在服务端渲染时一次性内联进 HTML，页面不再发起任何请求。
    /// </summary>
    internal const string SnapshotTemplate = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Seat Map</title>
<style>
  html,body{margin:0;background:#111;color:#eee;font:12px/1.7 system-ui,"Segoe UI",sans-serif}
  #bar{padding:8px 12px;white-space:pre-wrap}
  canvas{display:block;image-rendering:pixelated;background:#111}
  .g{color:#2ecc40}.r{color:#e43737}
  #err{padding:0 12px 8px;color:#e43737}
</style>
</head>
<body>
<div id="bar">total <b>__TOTAL__</b> · free <b class="g" id="f">__FREE__</b> · used <b class="r" id="u">__USED__</b> · dot __DOT__px · gap __GAP__px</div>
<div id="err"></div>
<canvas id="c"></canvas>
<script>
(function(){
  "use strict";
  var BITS=__BITS__,TOTAL=__TOTAL__,COLS=__COLS__,DOT=__DOT__,GAP=__GAP__,FREE=__FREE__,CELL=DOT+GAP;
  var FREE_RGB=[46,204,64],USED_RGB=[228,55,55],BG_RGB=[17,17,17];

  var flags=null;
  function decode(b64){
    var bin=atob(b64),a=new Uint8Array(bin.length);
    for(var i=0;i<bin.length;i++)a[i]=bin.charCodeAt(i);
    return a;
  }
  // 1 = 空闲（与服务端 /api/list 的 freeBit 约定一致）
  // 必须返回布尔值：调用处以 !== 做严格比较，返回 0/1 会因类型不同而永远不等。
  function isFree(i){return ((flags[i>>3]>>(i&7))&1)===1;}

  var rows=Math.ceil(TOTAL/COLS)||1;
  var cv=document.getElementById('c');
  cv.width=COLS*CELL; cv.height=rows*CELL;
  var ctx=cv.getContext('2d',{alpha:false});

  function draw(){
    if(CELL===1){
      // 大规模：一次 ImageData 写入。逐 fillRect 在百万级会慢 1~2 个数量级。
      var cells=rows*COLS,img=ctx.createImageData(COLS,rows),d=img.data;
      for(var i=0;i<cells;i++){
        var o=i<<2;
        if(i<TOTAL){
          var c=isFree(i)?FREE_RGB:USED_RGB;
          d[o]=c[0];d[o+1]=c[1];d[o+2]=c[2];
        }else{
          d[o]=BG_RGB[0];d[o+1]=BG_RGB[1];d[o+2]=BG_RGB[2];  // 尾行补齐为背景色
        }
        d[o+3]=255;
      }
      ctx.putImageData(img,0,0);
    }else{
      ctx.fillStyle='rgb(17,17,17)';
      ctx.fillRect(0,0,cv.width,cv.height);
      // 两遍着色，减少 fillStyle 切换次数
      for(var pass=1;pass>=0;pass--){
        ctx.fillStyle=pass?'rgb(46,204,64)':'rgb(228,55,55)';
        for(var i=0;i<TOTAL;i++){
          if(isFree(i)!==(pass===1))continue;
          ctx.fillRect((i%COLS)*CELL,((i/COLS)|0)*CELL,DOT,DOT);
        }
      }
    }
  }

  var freeCount=0,usedCount=0;
  function recount(){
    freeCount=0;
    var full=TOTAL>>3;
    for(var b=0;b<full;b++){
      var v=flags[b],c=0;
      while(v){c+=v&1;v>>=1;}
      freeCount+=c;
    }
    for(var i=full<<3;i<TOTAL;i++) if(isFree(i)) freeCount++;
    usedCount=TOTAL-freeCount;
  }

  try{
    flags=decode(BITS);
    if(flags.length!==Math.ceil(TOTAL/8))throw new Error('bitmap length mismatch');
    recount();
    document.getElementById('f').textContent=freeCount.toLocaleString();
    document.getElementById('u').textContent=usedCount.toLocaleString();
    draw();
  }catch(e){
    document.getElementById('err').textContent='render failed: '+e.message;
  }

  // 供 /statusDynamic 复用渲染逻辑时挂到全局
  window.SeatMap={draw:draw,decode:decode,setFlags:function(f){flags=f;},recount:recount,
                  get stats(){return {free:freeCount,used:usedCount,total:TOTAL};},
                  layout:{total:TOTAL,cols:COLS,dot:DOT,gap:GAP,cell:CELL,rows:rows}};
})();
</script>
</body>
</html>
""";

    /// <summary>
    /// 动态页：内联同一套渲染逻辑，并用可设定的 Hz 轮询 GET /api/list 刷新位图。
    /// 轮询频率通过 ?hz= 传入（默认 1 Hz，范围 0.1..20）。
    /// </summary>
    internal const string DynamicTemplate = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>Seat Map (live)</title>
<style>
  html,body{margin:0;background:#111;color:#eee;font:12px/1.7 system-ui,"Segoe UI",sans-serif}
  #bar{padding:8px 12px;white-space:pre-wrap}
  canvas{display:block;image-rendering:pixelated;background:#111}
  .g{color:#2ecc40}.r{color:#e43737}
  #err{padding:0 12px 8px;color:#e43737}
</style>
</head>
<body>
<div id="bar">total <b>__TOTAL__</b> · free <b class="g" id="f">-</b> · used <b class="r" id="u">-</b> · dot __DOT__px · gap __GAP__px · <span id="hzinfo">__HZ__ Hz</span> · <span id="tick">-</span></div>
<div id="err"></div>
<canvas id="c"></canvas>
<script>
(function(){
  "use strict";
  var TOTAL=__TOTAL__,COLS=__COLS__,DOT=__DOT__,GAP=__GAP__,HZ=__HZ__,CELL=DOT+GAP;
  var FREE_RGB=[46,204,64],USED_RGB=[228,55,55],BG_RGB=[17,17,17];
  var flags=null;

  function decode(b64){
    var bin=atob(b64),a=new Uint8Array(bin.length);
    for(var i=0;i<bin.length;i++)a[i]=bin.charCodeAt(i);
    return a;
  }
  function isFree(i){return ((flags[i>>3]>>(i&7))&1)===1;}

  var rows=Math.ceil(TOTAL/COLS)||1;
  var cv=document.getElementById('c');
  cv.width=COLS*CELL; cv.height=rows*CELL;
  var ctx=cv.getContext('2d',{alpha:false});

  function draw(){
    if(CELL===1){
      var cells=rows*COLS,img=ctx.createImageData(COLS,rows),d=img.data;
      for(var i=0;i<cells;i++){
        var o=i<<2;
        if(i<TOTAL){
          var c=isFree(i)?FREE_RGB:USED_RGB;
          d[o]=c[0];d[o+1]=c[1];d[o+2]=c[2];
        }else{
          d[o]=BG_RGB[0];d[o+1]=BG_RGB[1];d[o+2]=BG_RGB[2];
        }
        d[o+3]=255;
      }
      ctx.putImageData(img,0,0);
    }else{
      ctx.fillStyle='rgb(17,17,17)';
      ctx.fillRect(0,0,cv.width,cv.height);
      for(var pass=1;pass>=0;pass--){
        ctx.fillStyle=pass?'rgb(46,204,64)':'rgb(228,55,55)';
        for(var i=0;i<TOTAL;i++){
          if(isFree(i)!==(pass===1))continue;
          ctx.fillRect((i%COLS)*CELL,((i/COLS)|0)*CELL,DOT,DOT);
        }
      }
    }
  }

  var elF=document.getElementById('f'),elU=document.getElementById('u'),
      elErr=document.getElementById('err'),elTick=document.getElementById('tick');
  var timer=null,busy=false,failCount=0,lastOk=0;

  function paint(freeCount){
    var used=TOTAL-freeCount;
    elF.textContent=freeCount.toLocaleString();
    elU.textContent=used.toLocaleString();
    var now=new Date();
    elTick.textContent='@'+now.toLocaleTimeString();
  }

  function pull(){
    if(busy)return;
    busy=true;
    var t0=performance.now();
    fetch('/api/list',{cache:'no-store'})
      .then(function(r){
        if(!r.ok)throw new Error('HTTP '+r.status);
        return r.json();
      })
      .then(function(j){
        var f=decode(j.bits);
        if(f.length!==Math.ceil(j.count/8))throw new Error('bitmap length mismatch');
        flags=f;
        draw();
        paint(j.free);
        failCount=0;
        lastOk=performance.now()-t0;
      })
      .catch(function(e){
        failCount++;
        elErr.textContent='refresh failed ('+failCount+'): '+e.message;
      })
      .then(function(){
        busy=false;
        elErr.textContent=failCount===0?'':'refresh failed ('+failCount+')';
      });
  }

  var interval=Math.max(50,Math.round(1000/HZ));
  pull();
  timer=setInterval(pull,interval);

  // 页面隐藏时暂停轮询，避免后台标签页持续压服务端
  document.addEventListener('visibilitychange',function(){
    if(document.hidden){ clearInterval(timer); timer=null; }
    else if(!timer){ pull(); timer=setInterval(pull,interval); }
  });
})();
</script>
</body>
</html>
""";
}
