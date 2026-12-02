namespace GameStream.Server.Web;

/// <summary>
/// O Chrome sem janela não desenha a lista de um &lt;select&gt; (ela é uma janela do próprio navegador, fora da página): o clique "abre" uma lista
/// invisível e não dá para escolher (ex.: servidor/região). Este script, injetado em toda página, troca essa lista por uma lista desenhada DENTRO da página,
/// que aparece na imagem e aceita o clique/toque do celular.
/// </summary>
internal static class SelectPolyfill
{
    public const string Script = """
        (function(){
          function box(){return document.getElementById('__gs_sel');}
          function close(){var b=box();if(b)b.remove();}
          addEventListener('mousedown',function(ev){
            var t=ev.target,b=box();
            if(b&&t&&b.contains(t))return;
            if(!t||t.tagName!=='SELECT'||t.multiple||t.disabled){close();return;}
            ev.preventDefault();ev.stopPropagation();close();
            var r=t.getBoundingClientRect();
            var d=document.createElement('div');d.id='__gs_sel';
            d.style.cssText='position:fixed;z-index:2147483647;background:#fff;color:#000;border:2px solid #333;font:16px sans-serif;max-height:60vh;overflow:auto;box-sizing:border-box;min-width:'+Math.max(r.width,160)+'px;left:'+Math.max(0,Math.min(r.left,innerWidth-170))+'px;top:'+Math.max(0,Math.min(r.bottom,innerHeight-60))+'px';
            Array.prototype.forEach.call(t.options,function(o,i){
              var it=document.createElement('div');it.textContent=o.text;
              it.style.cssText='padding:8px 12px;cursor:pointer;'+(i===t.selectedIndex?'background:#cde;':'');
              it.addEventListener('mousedown',function(e){e.preventDefault();e.stopPropagation();t.selectedIndex=i;
                t.dispatchEvent(new Event('input',{bubbles:true}));t.dispatchEvent(new Event('change',{bubbles:true}));close();},true);
              d.appendChild(it);
            });
            document.documentElement.appendChild(d);
          },true);
        })();
        """;
}
