"""Regenerate the search-only gazetteer with Python 3.11, pypinyin 0.55 and
geonamescache 3.0.2. Pass the official GeoNames CN.zip as the only argument.
"""
import json, re, sys, unicodedata, zipfile
from pathlib import Path
from pypinyin import lazy_pinyin
import geonamescache

assets = Path('src/DeskBox/Assets/Cities')
original = json.loads((assets/'cities.json').read_text(encoding='utf-8-sig'))
with zipfile.ZipFile(sys.argv[1]) as archive:
    rows = [line.decode().strip().split('\t') for line in archive.open('CN.txt')
            if any(token in line for token in (b'\tADM1\t', b'\tADM2\t', b'\tADM3\t'))]
provinces = dict(zip('01 02 03 04 05 06 07 08 09 10 11 12 13 14 15 16 18 19 20 21 22 23 24 25 26 28 29 30 31 32 33'.split(),
    '安徽 浙江 江西 江苏 吉林 青海 福建 黑龙江 河南 河北 湖南 湖北 新疆 西藏 甘肃 广西 贵州 辽宁 内蒙古 宁夏 北京 上海 山西 山东 陕西 天津 云南 广东 海南 四川 重庆'.split()))
local = {
    'Tokyo':'ja=東京|ko=도쿄|ru=Токио|es=Tokio|de=Tokio|ar=طوكيو',
    'Osaka':'ja=大阪', 'Kyoto':'ja=京都','Fukuoka':'ja=福岡','Hokkaido':'ja=北海道',
    'Nagoya':'ja=名古屋','Sapporo':'ja=札幌','Yokohama':'ja=横浜',
    'Seoul':'ko=서울|ja=ソウル|fr=Séoul|es=Seúl|ru=Сеул','Busan':'ko=부산|ja=釜山',
    'Munich':'de=München|fr=Munich|es=Múnich|ru=Мюнхен|ja=ミュンヘン|ko=뮌헨',
    'Berlin':'ja=ベルリン|ru=Берлин|es=Berlín', 'Vienna':'de=Wien|fr=Vienne|es=Viena',
    'New York':'ja=ニューヨーク|ko=뉴욕|ru=Нью-Йорк|es=Nueva York|pt=Nova York',
    'Sao Paulo':'pt=São Paulo|es=São Paulo','Mexico City':'es=Ciudad de México',
    'Beijing':'ja=北京|ko=베이징|ru=Пекин|fr=Pékin|de=Peking|es=Pekín|pt=Pequim',
    'Wuhan':'ja=武漢|ko=우한|ru=Ухань','Shanghai':'ja=上海|ko=상하이|ru=Шанхай',
    'Cairo':'ar=القاهرة|fr=Le Caire|es=El Cairo','Dubai':'ar=دبي','Riyadh':'ar=الرياض',
    'New Delhi':'hi=नई दिल्ली|bn=নতুন দিল্লি','Mumbai':'hi=मुंबई','Kolkata':'bn=কলকাতা',
    'Istanbul':'tr=İstanbul|ru=Стамбул','Moscow':'ru=Москва|fr=Moscou|de=Moskau|es=Moscú',
    'London':'fr=Londres|es=Londres|pt=Londres|ja=ロンドン|ru=Лондон|ko=런던',
    'Paris':'es=París|pt=Paris|ja=パリ|ko=파리|ru=Париж','Rome':'es=Roma|de=Rom|pt=Roma',
    'Taipei':'ja=台北|ko=타이베이','Hong Kong':'ja=香港|ko=홍콩','Singapore':'ja=シンガポール',
    'Dhaka':'bn=ঢাকা|hi=ढाका','Delhi':'hi=दिल्ली|bn=দিল্লি','Lisbon':'pt=Lisboa',
}
def norm(s):
    return ''.join(ch for ch in unicodedata.normalize('NFKD',s).casefold() if ch.isalnum())
def pinyin(s):
    py=lazy_pinyin(s)
    if s.startswith('长') and s[:2] in ('长沙','长春','长江','长安','长宁','长乐','长寿','长治'): py[0]='chang'
    if s.startswith('朝阳'):py[0]='chao'
    return ''.join(py), ''.join(x[0] for x in py if x)
def zhname(r):
    names=[n for n in r[3].split(',') if re.fullmatch(r'[一-鿿]{2,}', n)]
    suff=('市','州','地区','盟') if r[7]=='ADM2' else ('区','县','市','旗','林区','特区')
    candidates=[n for n in names if n.endswith(suff)]
    en=norm(r[2])
    return max(candidates or names, key=lambda n:(pinyin(n)[0]==en,en.startswith(pinyin(n)[0]),len(n)),default='')
def stem(n):
    return n[:-1] if len(n)>2 and n.endswith(('市','县','区')) else n
def clean(v):
    return str(v).replace('\t',' ').replace('\r',' ').replace('\n',' ')
def emit(*fields):
    lines.append('\t'.join(map(clean,fields)).rstrip())
lines=[]
global_cities=geonamescache.GeonamesCache().get_cities()
grid={}
for city in global_cities.values():
    grid.setdefault((int(city['latitude']),int(city['longitude'])),[]).append(city)
for c in original:
    x,y=c['lat'],c['lon']
    nearby=[g for lat in range(int(x)-1,int(x)+2) for lon in range(int(y)-1,int(y)+2)
            for g in grid.get((lat,lon),[]) if (g['latitude']-x)**2+(g['longitude']-y)**2 < .09]
    candidates=[g for g in nearby if norm(c['en'])==norm(g['name']) or c['zh'] in g['alternatenames']]
    g=max(candidates,key=lambda z:z['population'],default={})
    overrides={'New York':'5128581', 'Washington D.C.':'4140963'}
    if c['en'] in overrides: g=global_cities[overrides[c['en']]]
    names=set(g.get('alternatenames',[]))
    # Exclude historical codes, short airport codes and long administrative phrases.
    aliases=sorted({n for n in names if 3<=len(n)<=24 and all(a.isalpha() or a in " -'’" for a in n)
                    and n.lower()!=c['en'].lower() and n!=c['zh'] and not n.isupper()})
    aliases+=dict(Tokyo=['とうきょう','トウキョウ','東京都'],Seoul=['서울특별시'],Munich=['Muenchen'],
                  Harbin=['haerbin'],Urumqi=['wulumuqi'],**{'New York':['nyc','纽约市']}).get(c['en'],[])
    emit('L',c['zh'],c['en'],g.get('geonameid',0),g.get('countrycode','MY' if c['en']=='Penang' else 'CN'),
         g.get('timezone','Asia/Kuala_Lumpur' if c['en']=='Penang' else 'Asia/Shanghai'),
         pinyin(c['zh'])[1],local.get(c['en'],''),'|'.join(aliases))
for name,zh,identifier in [('Dhaka','达卡','1185241'),('Delhi','德里','1273294')]:
    if any(c['en']==name for c in original): continue
    g=global_cities[identifier]
    emit('G',zh,name,identifier,g['countrycode'],g['timezone'],pinyin(zh)[1],local[name],'',
         g['latitude'],g['longitude'],*pinyin(zh)[:1],'孟加拉国' if name=='Dhaka' else '印度',
         'Bangladesh' if name=='Dhaka' else 'India')
parents={r[11]:zhname(r) for r in rows if r[7]=='ADM2'}
english={r[10]:r[2].replace(' Shi','').replace(' Sheng','').split(' Autonomous')[0] for r in rows if r[7]=='ADM1'}
seen=set()
for r in sorted(rows,key=lambda v:v[0]):
    if r[7] not in ('ADM2','ADM3') or r[10] not in provinces: continue
    name=zhname(r)
    if not name or name in ('市辖区','县','直辖县级行政区划'):continue
    province=provinces[r[10]]
    parent=stem(parents.get(r[11],'')) if r[7]=='ADM3' else ''
    if parent==province: parent=''
    if r[7]=='ADM2' and any(c['zh']==stem(name) and c['country_en']=='China' for c in original):continue
    if (province,parent,name) in seen:continue
    seen.add((province,parent,name))
    py,abbr=pinyin(stem(name))
    suffix={'市':'City','区':'District','县':'County','旗':'Banner'}.get(name[-1],'')
    en=(py.capitalize()+' '+suffix).strip()
    emit('D' if r[7]=='ADM3' else 'C',name,en,r[0],'CN',r[17],abbr,'',r[1],r[4],r[5],py,
         province,english[r[10]],parent,pinyin(parent)[0].capitalize() if parent else '')
(assets/'places.tsv').write_text('\n'.join(lines)+'\n',encoding='utf-8')
