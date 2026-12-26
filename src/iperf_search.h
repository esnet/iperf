/*
 * iperf_search.h — --search (허용 손실률 기준 UDP 최적 속도 탐색)
 *
 *   iperf_search_run : --search일 때 main.c의 run()이 iperf_run_client() 대신 호출
 */
#ifndef __IPERF_SEARCH_H
#define __IPERF_SEARCH_H

#include "iperf.h"

/*
 *   test       : 옵션 파싱이 끝난 클라이언트 test (test->search == 1). 출력·기준값용
 *   argc, argv : main()이 받은 명령줄. 시험마다 새 test를 만들어 다시 파싱하는 데 쓴다
 *   return     : 성공 0, 실패 -1 (i_errno 설정)
 */
int iperf_search_run(struct iperf_test *test, int argc, char **argv);

#endif /* __IPERF_SEARCH_H */
