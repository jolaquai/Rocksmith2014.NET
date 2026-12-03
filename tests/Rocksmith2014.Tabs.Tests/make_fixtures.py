import guitarpro as gp, sys
def make(version, path):
    s = gp.Song()
    s.title='Fixture'; s.artist='Tester'; s.album='Alb'; s.tempo=120
    s.measureHeaders=[]
    s.tracks=[]
    for i in range(5):
        h = gp.MeasureHeader(); 
        h.number=i+1
        h.timeSignature = gp.TimeSignature(numerator=4 if i!=3 else 3, denominator=gp.Duration(4))
        if i==0:
            h.marker = gp.Marker(title='Intro'); h.isRepeatOpen=True
        if i==2: h.repeatClose=1
        if i==4: h.marker = gp.Marker(title='Outro')
        s.addMeasureHeader(h)
    t = gp.Track(s); t.name='Guitar'
    t.strings=[gp.GuitarString(n+1,v) for n,v in enumerate([64,59,55,50,45,40])]
    s.tracks.append(t)
    for mi,m in enumerate(t.measures):
        v=m.voices[0]
        n = 4 if mi!=3 else 3
        for b in range(n):
            beat=gp.Beat(v); beat.start=m.start+b*960
            beat.duration=gp.Duration(4); beat.status=gp.BeatStatus.normal
            note=gp.Note(beat); note.string=1+(b%6); note.value=b+mi; note.velocity=95
            if mi==1 and b==1:
                note.effect.hammer=True
                note.effect.palmMute=True
            beat.notes.append(note)
            if mi==1 and b==2:
                mt=gp.MixTableChange(); mt.tempo=gp.MixTableItem(90, 0); beat.effect.mixTableChange=mt
            v.beats.append(beat)
    gp.write(s, path, version=version)
make((5,1,0),'fx51.gp5'); make((5,0,0),'fx50.gp5')

def multi(path):
    s = gp.Song(); s.title='Multi'; s.tempo=100
    s.measureHeaders=[]; s.tracks=[]
    for i in range(3):
        h = gp.MeasureHeader(); h.number=i+1; h.repeatClose = 1 if i>0 else -1
        s.addMeasureHeader(h)
    for ti in range(3):
        t = gp.Track(s, number=ti+1); t.name=f'T{ti}'
        t.strings=[gp.GuitarString(n+1,v) for n,v in enumerate([64,59,55,50,45,40])]
        if ti==2: t.channel.channel=9
        s.tracks.append(t)
    def add(v, dur, fret, tie=False, status=gp.BeatStatus.normal):
        b=gp.Beat(v); b.duration=dur; b.status=status
        n=gp.Note(b); n.string=1; n.value=fret; n.type=gp.NoteType.tie if tie else gp.NoteType.normal
        b.notes.append(n); v.beats.append(b); return b, n
    for ti,t in enumerate(s.tracks):
        base=5+ti
        v=t.measures[0].voices[0]
        b,n=add(v, gp.Duration(1), base)
        v=t.measures[1].voices[0]
        add(v, gp.Duration(1), 0, tie=True)
        v=t.measures[2].voices[0]
        for k in range(7):
            b,n=add(v, gp.Duration(16, tuplet=gp.Tuplet(7,4)), k)
            if ti: continue
            if k==0:
                n.effect.bend=gp.BendEffect(type=gp.BendType.bend, value=100, points=[gp.BendPoint(0,0), gp.BendPoint(12,4)])
                n.effect.grace=gp.GraceEffect(fret=3); b.effect.chord=gp.Chord(6, name='E5', newFormat=True, sharp=True, root=gp.PitchClass(4), type=gp.ChordType.power, extension=gp.ChordExtension.none, bass=gp.PitchClass(4), tonality=gp.ChordAlteration.perfect, add=False, fifth=gp.ChordAlteration.perfect, ninth=gp.ChordAlteration.perfect, eleventh=gp.ChordAlteration.perfect, firstFret=1, show=True)
            if k==1: n.effect.harmonic=gp.ArtificialHarmonic(gp.PitchClass(4), gp.Octave.ottava); n.effect.trill=gp.TrillEffect(fret=3, duration=gp.Duration(16))
            if k==2: n.effect.harmonic=gp.TappedHarmonic(12); n.effect.tremoloPicking=gp.TremoloPickingEffect(duration=gp.Duration(16))
            if k==3: n.effect.slides=[gp.SlideType.shiftSlideTo]; b.text='txt'; n.effect.leftHandFinger=gp.Fingering(1)
            if k==4:
                mt=gp.MixTableChange(volume=gp.MixTableItem(10,2), reverb=gp.MixTableItem(5,1), tempo=gp.MixTableItem(140,0)); b.effect.mixTableChange=mt
        add(v, gp.Duration(2), 1); add(v, gp.Duration(4), 2)
    gp.write(s, path, version=(5,1,0))
multi('fxmulti.gp5')
# sanity roundtrip
s=gp.parse('fx51.gp5'); print(len(s.measureHeaders), [h.repeatClose for h in s.measureHeaders], s.tracks[0].measures[1].voices[0].beats[2].effect.mixTableChange.tempo.value)
