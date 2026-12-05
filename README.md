# FastFind

NTFS MFT를 메모리에 올려 두고 입력하는 즉시 찾는 Everything 스타일 파일 검색기 (WPF, .NET 10).

- 정규식, AND/OR/NOT, `ext:` `path:` `case:` `ww:` 등 검색 함수, 필터
- USN 저널로 실시간 갱신, 시스템 트레이 상주
- 관리자 권한 필요 (볼륨 직접 읽기)

## 빌드

```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

자가 테스트: `FastFind.exe --selftest`

다운로드: https://keisoft.kr/fastfind/
