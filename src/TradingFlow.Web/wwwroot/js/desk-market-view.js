/* Desk market facts of one row: completed daily values, session volume and the change since the previous close. */
'use strict';
window.createDeskMarketView = ({ el, getSnapshot, isConnected }) => {
    const { money, number, when, exchangeDate } = window.TradingFlowDeskFormat;

    // Use only the server's completed daily observation; never substitute quotes, another ticker or future bars.
    function dailyTechnical(row){
        const technical=row.technical,stamp=Date.parse(technical?.timestamp),readAt=Date.parse(getSnapshot()?.readAtUtc);
        return technical&&['ready','insufficient'].includes(row.observation?.state)&&technical.timeframe==='1d'&&
            (!technical.ticker||technical.ticker.toUpperCase()===row.membership.symbol.toUpperCase())&&
            Number.isFinite(stamp)&&Number.isFinite(readAt)&&stamp<=readAt?technical:null;
    }
    // Keep the bar/feed source visible in detail and explain retained history when the stream disconnects.
    function dailyTechnicalDetail(row){
        const technical=dailyTechnical(row);
        return technical?(isConnected()?'':'Disconnected · last observed ')+ 'Completed 1d bar · '+when(technical.timestamp)+' · '+(technical.dataFeed||'Feed unavailable'):
            'Daily indicators unavailable · '+(row.observation?.detail||'No verified completed daily snapshot.');
    }
    // Accept only the server's matching daily volume receipt; completed technical-bar volume is never a substitute.
    function sessionVolume(row){
        const value=row.sessionVolume,readAt=Date.parse(getSnapshot()?.readAtUtc),asOf=Date.parse(value?.asOfUtc),barAt=Date.parse(value?.barTimestamp);
        const date=value?.sessionDate,today=exchangeDate(getSnapshot()?.readAtUtc);
        const validDate=typeof date==='string'&&/^\d{4}-\d{2}-\d{2}$/.test(date)&&Number.isFinite(Date.parse(date+'T00:00:00Z'))&&new Date(date+'T00:00:00Z').toISOString().slice(0,10)===date;
        return value&&String(value.ticker||'').toUpperCase()===row.membership.symbol.toUpperCase()&&
            typeof value.volume==='number'&&Number.isFinite(value.volume)&&value.volume>=0&&
            Number.isFinite(readAt)&&Number.isFinite(asOf)&&Number.isFinite(barAt)&&barAt<=asOf&&asOf<=readAt&&
            validDate&&today&&date<=today&&date===exchangeDate(value.barTimestamp)&&String(value.feed||'').toLowerCase()==='sip'?value:null;
    }
    // Shows today's volume as a share of a normal full day and the ATR; the completed day's relative volume stays in the tooltip.
    function renderDailyCells(node,row){
        const technical=dailyTechnical(row), detail=dailyTechnicalDetail(row), rvol=node.querySelector('.watch-rvol');
        const relative=technical?.relativeVolume, atr=technical?.atr, today=sessionVolume(row), share=today?row.volumeAgainstNormal:null;
        const known=Number.isFinite(share)&&share>=0;
        rvol.querySelector('strong').textContent=known?Math.round(share*100)+'%':'—';
        // The column header says "Volume · ATR", so the cell shows the ATR dollar value without repeating the label.
        rvol.querySelector('small').textContent=Number.isFinite(atr)&&atr>=0?money(atr):'—';
        rvol.title=(today?'Volume '+new Intl.NumberFormat().format(today.volume)+' shares on '+today.sessionDate+(known?', '+Math.round(share*100)+'% of a normal full day':', not compared: no trade in the newest session or no normal day known'):'Volume today is not known')+
            ' · RVOL of the last completed day '+(Number.isFinite(relative)&&relative>=0?number(relative)+'×':'—')+' · ATR '+money(atr)+' · '+detail;
    }

    // With bid and ask far apart (the server marks it) the row shows Alpaca's last trade, because their middle says little.
    const usesLastTrade=row=>Boolean(row?.quote?.isWide);
    // The price a row shows and compares; null when it is not known. Orders keep using the bid and the ask.
    const shownPrice=row=>(usesLastTrade(row)?row.lastTrade?.price:row?.quote?.midPrice)??null;
    // When the shown price is from.
    const shownPriceTime=row=>usesLastTrade(row)?row.lastTrade?.tradedAtUtc:row?.quote?.timestamp;
    // True when the shown price is more than two minutes old, the age at which the Desk marks prices as stale.
    const priceIsOld=row=>!(Date.now()-Date.parse(shownPriceTime(row))<=120000);
    // The daily indicators of a Desk row, in column order.
    const rowTrends=[['ema21','E21','EMA 21'],['sma50','S50','SMA 50'],['sma200','S200','SMA 200']];
    // Shows for each daily indicator whether the current price is above (▲) or below (▼) it; "—" when it has no value yet.
    function renderTrendCell(node,row){
        const cell=node.querySelector('.watch-row-trend'), technical=dailyTechnical(row);
        const quoted=shownPrice(row)>0, price=quoted?shownPrice(row):row.previousClose?.close;
        const priceName=quoted?(usesLastTrade(row)?'last trade ':'midpoint ')+money(price)+(priceIsOld(row)?' (older, '+when(shownPriceTime(row))+')':''):'previous close '+money(price);
        const warming=row.observation?.state==='insufficient'?' · few daily candles, the value is still settling':'';
        if(!cell.childElementCount)cell.append(...rowTrends.map(()=>{const chip=document.createElement('span');chip.className='watch-trend-chip';return chip;}));
        const smaShort=[Number.isFinite(technical?.sma10)?'SMA 10 '+money(technical.sma10):'',Number.isFinite(technical?.sma20)?'SMA 20 '+money(technical.sma20):''].filter(Boolean).join(' · ');
        rowTrends.forEach(([key,short,name],index)=>{
            // With fewer than 50 daily candles (no SMA 50 yet) an EMA 21 still follows its starting average too closely to show.
            const chip=cell.children[index], value=key==='ema21'&&technical?.sma50==null?null:technical?.[key];
            const known=Number.isFinite(value)&&value>0&&price>0, above=known&&price>=value;
            chip.textContent=short+(known?above?'▲':'▼':'—');
            chip.dataset.trend=known?above?'above':'below':'none';
            chip.title=known?name+' (day) '+money(value)+' · '+priceName+' is '+number(Math.abs(price/value-1)*100)+'% '+(above?'above':'below')+(smaShort?' · '+smaShort:'')+warming+' · '+dailyTechnicalDetail(row)
                :name+' (day) has no value yet'+(smaShort?' · '+smaShort:'')+' · '+dailyTechnicalDetail(row);
        });
    }

    // Names the columns of the view before the open; the other views keep the names from the page.
    const pageHeads=['trend-head','volume-head'].map(id=>({node:el(id),text:el(id)?.textContent,title:el(id)?.title}));
    const morningHeads=[['News · sector fund','The newest clearly good or bad headline about the company, and the move of its sector fund since the last close'],
        ['Volume before open','Volume before the open against the average of the last 20 trading days until the same time']];
    // Switches the table between the view before the open and the normal one.
    function showMorningView(isMorning){
        const table=document.querySelector('.watch-table');
        if(table)table.dataset.view=isMorning?'morning':'day';
        pageHeads.forEach(({node,text,title},index)=>{if(node)[node.textContent,node.title]=isMorning?morningHeads[index]:[text,title];});
    }
    // One row of the view before the open. The server wrote every word; a stock without news says so.
    function renderMorningCells(node,row){
        const morning=row.morning, volume=node.querySelector('.watch-rvol'), cell=node.querySelector('.watch-row-trend');
        volume.querySelector('strong').textContent=morning?.volume??'—';
        volume.querySelector('small').textContent='';
        if(volume.title!==(morning?.volumeDetail??''))volume.title=morning?.volumeDetail??'';
        const signature=JSON.stringify(morning??null);
        if(cell.dataset.signature===signature)return;
        cell.dataset.signature=signature;
        const news=document.createElement('span'), foot=document.createElement('small'), fund=document.createElement('span');
        news.className='watch-morning-news';news.dataset.tone=morning?.news?.tone??'muted';
        news.textContent=morning?.news?.headline??morning?.noNews??'News unknown';
        foot.className='watch-morning-foot';foot.textContent=morning?.news?morning.news.tone+' · '+morning.news.when:'';
        news.title=morning?.news?morning.news.headline+' · '+morning.news.detail:morning?.noNews==='No clear news'?'No clearly good or bad headline about this company in the last three trading days.':'It is not known whether there is news about this company. The line above the list says why.';
        fund.className='watch-morning-fund';fund.dataset.tone=morning?.fund?.tone??'muted';
        fund.textContent=morning?.fund?.label??'';fund.title=morning?.fund?.detail??'';
        foot.append(fund);
        cell.replaceChildren(news,foot);
    }

    // True only during the regular New York session, when "mid vs previous close" really is today's change.
    // The server sends the session as Closed, Overnight, Premarket, Regular, AfterHours or Unknown.
    function isRegularSession(){
        return String(getSnapshot()?.session||'').toLowerCase().startsWith('regular');
    }

    // Names the price that is being compared outside regular hours, without claiming the market is closed when the
    // session is overnight or could not be read.
    function quoteSessionLabel(row){
        if(usesLastTrade(row))return 'Last trade of '+when(shownPriceTime(row));
        const session=String(getSnapshot()?.session||'').toLowerCase();
        if(row.quote?.feed==='overnight'||session==='overnight')return 'Overnight quote';
        if(session.startsWith('pre'))return 'Pre-market quote';
        if(session.startsWith('post')||session==='afterhours')return 'After-hours quote';
        if(session.startsWith('closed'))return 'Latest quote (market closed)';
        return 'Latest quote (session unknown)';
    }

    // Says exactly what the percentage compares, e.g. "After-hours quote vs 2026-11-20 close $594.51". The previous
    // close is the latest completed session before today in New York, so on a weekday evening the figure includes
    // today's regular-session move as well as the after-hours move.
    function changeBasisTitle(row){
        const date=row.previousClose?.sessionDate;
        return quoteSessionLabel(row)+' vs '+(date?date+' close ':'previous close ')+money(row.previousClose?.close)+
            '. This includes every move since that close, not only the latest session.';
    }

    // Formats the shown price's percent change against the server's previous close with a non-colour direction glyph;
    // fails closed when either price is absent (the tooltip then still names the previous close when it is known).
    function formatRowDayChange(row){
        const prev = row.previousClose?.close, mid = shownPrice(row);
        const fallbackTitle = prev > 0 ? 'Prev close ' + money(prev) : '';
        if (!(prev > 0) || typeof mid !== 'number' || !Number.isFinite(mid)) return { text: '—', value: null, title: fallbackTitle };
        const pct = (mid / prev - 1) * 100;
        if (!Number.isFinite(pct)) return { text: '—', value: null, title: fallbackTitle };
        const abs = Math.abs(pct).toFixed(2) + '%';
        const title = isRegularSession() ? 'Today: ' + (usesLastTrade(row) ? 'last trade' : 'midpoint') + ' vs previous close ' + money(prev) : changeBasisTitle(row);
        if (pct > 0) return { text: '▲ +' + abs, value: pct, title };
        if (pct < 0) return { text: '▼ \u2212' + abs, value: pct, title };
        return { text: '0.00%', value: 0, title };
    }

    // Relabels the change column (text and tooltip) so it never claims "Day %" for an after-hours or weekend comparison.
    function renderChangeHeader(){
        const head=el('change-head');
        if(!head)return;
        const regular=isRegularSession();
        head.textContent=regular?'Price · today':'Price · since close';
        head.title=regular
            ?'Bid/ask midpoint now, or the last trade when bid and ask are more than 1% apart, and its percent change since the previous close'
            :'Latest bid/ask midpoint, or the last trade when bid and ask are more than 1% apart, and its percent change since the previous completed session\u2019s close; outside regular hours this includes every move since that close';
    }

    return { shownPrice, usesLastTrade, priceIsOld, dailyTechnical, dailyTechnicalDetail, renderDailyCells, renderTrendCell, showMorningView, renderMorningCells, formatRowDayChange, renderChangeHeader };
};
